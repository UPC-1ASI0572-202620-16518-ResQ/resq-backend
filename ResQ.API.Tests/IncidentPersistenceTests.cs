using ResQ.API.Incident_Management.Application.Internal.CommandServices;
using ResQ.API.Incident_Management.Domain.Model.Aggregates;
using ResQ.API.Incident_Management.Domain.Model.Commands;
using ResQ.API.Incident_Management.Domain.Model.ValueObjects;
using ResQ.API.Incident_Management.Infrastructure.Persistence.EFC.Repositories;
using ResQ.API.Shared.Infrastructure.Persistence.EFC.Configuration;
using ResQ.API.Shared.Infrastructure.Persistence.EFC.Repositories;
using Xunit;

namespace ResQ.API.Tests;

public sealed class IncidentPersistenceTests
{
    private static readonly Guid OrganizationId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private const int AssignedUserId = 7;

    [MySqlFact]
    public async Task ConsecutiveHumanActionsArePersistedAndReloaded()
    {
        using var database = new IsolatedMySql();
        var incidentId = SeedAssignedIncident(database);

        await RecordAction(database, incidentId, "ZONE_INSPECTED", "Primera inspección");
        await RecordAction(database, incidentId, "AREA_ISOLATED", "Segunda acción");

        await using var reload = database.CreateContext();
        var incident = await new IncidentRepository(reload).FindByIncidentIdAsync(OrganizationId, incidentId);
        Assert.NotNull(incident);
        // performed_at may be stored with second precision, so both actions can share a timestamp
        Assert.Equal(["AREA_ISOLATED", "ZONE_INSPECTED"],
            incident!.HumanActions.Select(action => action.ActionCode).Order());
        Assert.Equal(EIncidentStatus.InProgress, incident.Status);
    }

    [MySqlFact]
    public async Task SafeAndUnsafeVerificationsArePersisted()
    {
        using var database = new IsolatedMySql();
        var incidentId = SeedAssignedIncident(database);

        foreach (var safe in new[] { false, true })
        {
            await using var context = database.CreateContext();
            var repository = new IncidentRepository(context);
            var incident = await repository.FindByIncidentIdAsync(OrganizationId, incidentId);
            incident!.RecordSafetyVerification(AssignedUserId, safe, safe ? "safe" : "unsafe",
                Guid.NewGuid(), Guid.NewGuid(), 20m, DateTimeOffset.UtcNow, "TEMPERATURE_C|GreaterThan|12");
            await new UnitOfWork(context).CompleteAsync();
        }

        await using var reload = database.CreateContext();
        var stored = await new IncidentRepository(reload).FindByIncidentIdAsync(OrganizationId, incidentId);
        Assert.Equal(2, stored!.SafetyVerifications.Count);
        Assert.Contains(stored.SafetyVerifications, verification => verification.Safe);
        Assert.Contains(stored.SafetyVerifications, verification => !verification.Safe);
    }

    [MySqlFact]
    public async Task ActionsFromUnassignedUsersOrOtherOrganizationsAreRejectedWithoutWrites()
    {
        using var database = new IsolatedMySql();
        var incidentId = SeedAssignedIncident(database);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RecordAction(database, incidentId, "ZONE_INSPECTED", null, userId: AssignedUserId + 1));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            RecordAction(database, incidentId, "ZONE_INSPECTED", null, organizationId: Guid.NewGuid()));

        await using var reload = database.CreateContext();
        var incident = await new IncidentRepository(reload).FindByIncidentIdAsync(OrganizationId, incidentId);
        Assert.Empty(incident!.HumanActions);
    }

    [MySqlFact]
    public async Task LegacyAssignCannotReachAnotherOrganization()
    {
        using var database = new IsolatedMySql();
        var incidentId = SeedAssignedIncident(database, assign: false);

        await using (var context = database.CreateContext())
        {
            await Assert.ThrowsAsync<KeyNotFoundException>(() => CreateService(context)
                .Handle(new AssignIncidentCommand(Guid.NewGuid(), incidentId, Guid.NewGuid())));
        }

        await using var reload = database.CreateContext();
        var incident = await new IncidentRepository(reload).FindByIncidentIdAsync(OrganizationId, incidentId);
        Assert.Equal(EIncidentStatus.Active, incident!.Status);
        Assert.Null(incident.AssignedTo);
    }

    [MySqlFact]
    public async Task ReleasedIncidentCanBeAssumedByAnotherVolunteerAndKeepsTrace()
    {
        using var database = new IsolatedMySql();
        var incidentId = SeedAssignedIncident(database);

        await using (var context = database.CreateContext())
        {
            var service = CreateService(context);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.Handle(new ReleaseIncidentCommand(OrganizationId, incidentId, AssignedUserId + 1, null)));
            await service.Handle(new ReleaseIncidentCommand(OrganizationId, incidentId, AssignedUserId, "Turno terminado"));
        }

        await using (var context = database.CreateContext())
            await CreateService(context).Handle(
                new AssignIncidentToCurrentUserCommand(OrganizationId, incidentId, AssignedUserId + 1));

        await using var reload = database.CreateContext();
        var incident = await new IncidentRepository(reload).FindByIncidentIdAsync(OrganizationId, incidentId);
        Assert.Equal(EIncidentStatus.InProgress, incident!.Status);
        Assert.Equal(AssignedUserId + 1, incident.AssignedUserId);
        var release = Assert.Single(incident.HumanActions);
        Assert.Equal("INCIDENT_RELEASED", release.ActionCode);
        Assert.Equal(AssignedUserId, release.UserId);
    }

    private static Guid SeedAssignedIncident(IsolatedMySql database, bool assign = true)
    {
        using var context = database.CreateContext();
        var incident = Incident.Create(OrganizationId, new ZoneId(Guid.NewGuid()), ERiskType.Fire, ERiskLevel.Critical,
            Guid.NewGuid());
        if (assign) incident.AssignCurrentUser(AssignedUserId);
        context.Add(incident);
        context.SaveChanges();
        return incident.Id.Value;
    }

    private static async Task RecordAction(IsolatedMySql database, Guid incidentId, string code, string? notes,
        int userId = AssignedUserId, Guid? organizationId = null)
    {
        await using var context = database.CreateContext();
        var service = CreateService(context);
        await service.Handle(new RecordIncidentHumanActionCommand(
            organizationId ?? OrganizationId, incidentId, userId, code, notes));
    }

    internal static IncidentCommandService CreateService(AppDbContext context) => new(
        new IncidentRepository(context), null!, null!, null!, null!, null!, new UnitOfWork(context));
}
