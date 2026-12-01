using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ResQ.API.Alert_Management.Application.Internal.OutboundServices;
using ResQ.API.Alert_Management.Application.Internal.QueryServices;
using ResQ.API.Alert_Management.Domain.Model.Queries;
using ResQ.API.Alert_Management.Domain.Services;
using ResQ.API.Monitoring.Domain.Model.Queries;
using ResQ.API.Building_Management.Application.Internal.OutboundServices;
using ResQ.API.Building_Management.Domain.Model.Commands;
using ResQ.API.Building_Management.Domain.Model.ValueObjects;
using ResQ.API.Building_Management.Domain.Services;
using ResQ.API.Connectivity_Management.Application.Internal.OutboundServices;
using ResQ.API.Connectivity_Management.Interfaces.ACL;
using ResQ.API.Device_Management.Application.Internal.OutboundServices;
using ResQ.API.Device_Management.Domain.Model.Commands;
using ResQ.API.Device_Management.Domain.Model.ValueObjects;
using ResQ.API.Device_Management.Domain.Services;
using ResQ.API.Incident_Management.Application.Internal.OutboundServices;
using ResQ.API.Incident_Management.Domain.Model.Aggregates;
using ResQ.API.Incident_Management.Domain.Model.Commands;
using ResQ.API.Incident_Management.Domain.Model.Queries;
using ResQ.API.Incident_Management.Domain.Model.ValueObjects;
using ResQ.API.Incident_Management.Domain.Services;
using ResQ.API.Monitoring.Application.Internal.OutboundServices;
using ResQ.API.Monitoring.Domain.Model.Commands;
using ResQ.API.Monitoring.Domain.Services;
using ResQ.API.Risk_Detection.Application.Internal.OutboundServices;
using ResQ.API.Risk_Detection.Domain.Model.Commands;
using ResQ.API.Risk_Detection.Domain.Model.Queries;
using ResQ.API.Risk_Detection.Domain.Model.ValueObjects;
using ResQ.API.Risk_Detection.Domain.Repositories;
using ResQ.API.Risk_Detection.Domain.Services;
using ResQ.API.Shared.Domain.Repositories;
using ResQ.API.Shared.Infrastructure.Persistence.EFC.Configuration;
using ResQ.API.Shared.Infrastructure.Persistence.EFC.Repositories;
using Xunit;

namespace ResQ.API.Tests;

/// <summary>
/// Runs the real bounded-context services against a disposable MySQL database:
/// measurement → risk detection → critical incident → assume → act → verify → resolve → close.
/// </summary>
public sealed class IncidentLifecycleTests
{
    private static readonly Guid OrganizationId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private const int Volunteer = 7;

    [MySqlFact]
    public async Task CriticalIncidentCompletesItsLifecycleWithFreshSafeEvidence()
    {
        using var database = new IsolatedMySql();
        await using var provider = BuildServices(database);
        var site = await SeedSite(provider);
        var incidentId = await RaiseCriticalIncident(provider, site);

        await Run(provider, s => s.Handle(new AssignIncidentToCurrentUserCommand(OrganizationId, incidentId, Volunteer)));
        await Run(provider, s => s.Handle(new RecordIncidentHumanActionCommand(OrganizationId, incidentId, Volunteer, "ZONE_INSPECTED", "Inspección")));
        await Run(provider, s => s.Handle(new RecordIncidentHumanActionCommand(OrganizationId, incidentId, Volunteer, "AREA_VENTILATED", null)));

        // Still hot: the verification is persisted as unsafe and resolution is refused
        await Heartbeat(provider, site.DeviceId);
        await Measure(provider, site.DeviceId, 27.5m);
        var unsafeCheck = await Run(provider, s => s.Handle(new VerifyIncidentSafetyCommand(OrganizationId, incidentId, Volunteer)));
        Assert.False(unsafeCheck.Safe);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(provider, s => s.Handle(new ResolveIncidentAsCurrentUserCommand(OrganizationId, incidentId, Volunteer, "Controlado"))));

        // Cooled down: fresh evidence on the safe side of the original rule.
        // The MySQL provider reads timestamps back with whole seconds, so keep verifications a second apart.
        await Task.Delay(TimeSpan.FromSeconds(1.1));
        await Heartbeat(provider, site.DeviceId);
        await Measure(provider, site.DeviceId, 9m);
        var safeCheck = await Run(provider, s => s.Handle(new VerifyIncidentSafetyCommand(OrganizationId, incidentId, Volunteer)));
        Assert.True(safeCheck.Safe, safeCheck.Reason);
        Assert.Equal("TEMPERATURE_C|GreaterThan|12", safeCheck.RuleSnapshot?.Split('.')[0]);

        await Run(provider, s => s.Handle(new ResolveIncidentAsCurrentUserCommand(OrganizationId, incidentId, Volunteer, "Zona controlada")));
        await Run(provider, s => s.Handle(new ChangeIncidentStatusAsCurrentUserCommand(OrganizationId, incidentId, Volunteer, EIncidentStatus.Closed)));

        var incident = await Load(provider, incidentId);
        Assert.Equal(EIncidentStatus.Closed, incident.Status);
        Assert.Equal(2, incident.HumanActions.Count);
        Assert.Equal(2, incident.SafetyVerifications.Count);
    }

    [MySqlFact]
    public async Task VerificationIsUnsafeWithoutConnectivityOrWhenTheDeviceIsInactiveOrMoved()
    {
        using var database = new IsolatedMySql();
        await using var provider = BuildServices(database);
        var site = await SeedSite(provider);
        var incidentId = await RaiseCriticalIncident(provider, site);
        await Run(provider, s => s.Handle(new AssignIncidentToCurrentUserCommand(OrganizationId, incidentId, Volunteer)));

        // No heartbeat ever registered: connectivity unknown
        await Measure(provider, site.DeviceId, 9m);
        var noConnectivity = await Verify(provider, incidentId);
        Assert.False(noConnectivity.Safe);
        Assert.Contains("not currently available", noConnectivity.Reason);

        // Device deactivated
        await Heartbeat(provider, site.DeviceId);
        await Measure(provider, site.DeviceId, 9m);
        await using (var scope = provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IDeviceCommandService>().Handle(
                new ChangeDeviceAdministrativeStatusCommand(OrganizationId, site.DeviceId, EDeviceAdministrativeStatus.Inactive));
        Assert.Contains("not active", (await Verify(provider, incidentId)).Reason);

        // Device moved to another zone and active again
        await using (var scope = provider.CreateAsyncScope())
        {
            var devices = scope.ServiceProvider.GetRequiredService<IDeviceCommandService>();
            await devices.Handle(new AssignDeviceToLocationCommand(OrganizationId, site.DeviceId, site.BuildingId, site.OtherZoneId));
            await devices.Handle(new ChangeDeviceAdministrativeStatusCommand(OrganizationId, site.DeviceId, EDeviceAdministrativeStatus.Active));
        }
        Assert.Contains("no longer belongs", (await Verify(provider, incidentId)).Reason);

        var incident = await Load(provider, incidentId);
        Assert.All(incident.SafetyVerifications, verification => Assert.False(verification.Safe));
        Assert.Equal(3, incident.SafetyVerifications.Count);
    }

    [MySqlFact]
    public async Task ResolutionIsRefusedWhenTheRiskReappearsAfterVerification()
    {
        using var database = new IsolatedMySql();
        await using var provider = BuildServices(database);
        var site = await SeedSite(provider);
        var incidentId = await RaiseCriticalIncident(provider, site);
        await Run(provider, s => s.Handle(new AssignIncidentToCurrentUserCommand(OrganizationId, incidentId, Volunteer)));

        await Heartbeat(provider, site.DeviceId);
        await Measure(provider, site.DeviceId, 9m);
        Assert.True((await Verify(provider, incidentId)).Safe);

        await Measure(provider, site.DeviceId, 30m);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(provider, s => s.Handle(new ResolveIncidentAsCurrentUserCommand(OrganizationId, incidentId, Volunteer, "x"))));
        Assert.Contains("detected again", error.Message);
    }

    [MySqlFact]
    public async Task AlertAndZoneRiskClearOnlyWhenTheSameVariableIsBackOnTheSafeSide()
    {
        using var database = new IsolatedMySql();
        await using var provider = BuildServices(database);
        var site = await SeedSite(provider);
        await RaiseCriticalIncident(provider, site);

        Assert.Equal(("ACTIVE", "RISK_ACTIVE"), await AlertAndZoneStatus(provider, site));

        // Another variable never clears a temperature risk
        await MeasureVariable(provider, site.DeviceId, "HUMIDITY", 40m, "PERCENT");
        Assert.Equal(("ACTIVE", "RISK_ACTIVE"), await AlertAndZoneStatus(provider, site));

        await Measure(provider, site.DeviceId, 9m);
        Assert.Equal(("CLEARED", "NORMAL"), await AlertAndZoneStatus(provider, site));

        // History is preserved: the alert is still listed, only its derived status changed
        await using var scope = provider.CreateAsyncScope();
        var alerts = await scope.ServiceProvider.GetRequiredService<IAlertQueryService>()
            .Handle(new GetAlertsQuery(OrganizationId, null, site.ZoneId, null, null, null));
        Assert.NotEmpty(alerts);
    }

    [MySqlFact]
    public async Task SupersededRuleIsVerifiedAgainstTheActiveReplacementAndKeepsOriginalEvidence()
    {
        using var database = new IsolatedMySql();
        await using var provider = BuildServices(database);
        var site = await SeedSite(provider);
        var incidentId = await RaiseCriticalIncident(provider, site);
        var detectionRuleId = await LinkedRuleId(provider, incidentId);
        await Run(provider, s => s.Handle(new AssignIncidentToCurrentUserCommand(OrganizationId, incidentId, Volunteer)));

        // The threshold was misconfigured; the zone profile is edited (12 °C → 30 °C) and the old rule superseded
        var replacementId = await ReplaceZoneRule(provider, site, "FIRE", 30m);

        await Heartbeat(provider, site.DeviceId);
        await Measure(provider, site.DeviceId, 28.4m);
        var verification = await Verify(provider, incidentId);

        Assert.True(verification.Safe, verification.Reason);
        Assert.True(verification.LinkedRuleSuperseded);
        Assert.Equal(detectionRuleId, verification.LinkedRuleId);
        Assert.Equal(replacementId.ToString(), verification.EvaluatedRuleIds);
        Assert.StartsWith("TEMPERATURE_C|GreaterThan|30", verification.RuleSnapshot);
        Assert.Contains("superseded", verification.Reason);
        Assert.Contains("|12", verification.Reason);

        await Run(provider, s => s.Handle(new ResolveIncidentAsCurrentUserCommand(OrganizationId, incidentId, Volunteer, "Umbral corregido")));

        // The original detection still points at the original rule and evidence
        Assert.Equal(detectionRuleId, await LinkedRuleId(provider, incidentId));
        var reloaded = await Load(provider, incidentId);
        Assert.Equal(EIncidentStatus.Resolved, reloaded.Status);
        var persisted = Assert.Single(reloaded.SafetyVerifications);
        Assert.True(persisted.LinkedRuleSuperseded);
        Assert.Equal(detectionRuleId, persisted.LinkedRuleId);
    }

    [MySqlFact]
    public async Task SupersededRuleStaysUnsafeWhileTheReplacementStillMatchesOrNoReplacementExists()
    {
        using var database = new IsolatedMySql();
        await using var provider = BuildServices(database);
        var site = await SeedSite(provider);
        var incidentId = await RaiseCriticalIncident(provider, site);
        await Run(provider, s => s.Handle(new AssignIncidentToCurrentUserCommand(OrganizationId, incidentId, Volunteer)));

        // The replacement threshold is still exceeded
        await ReplaceZoneRule(provider, site, "FIRE", 25m);
        await Heartbeat(provider, site.DeviceId);
        await Measure(provider, site.DeviceId, 28.4m);
        var stillHot = await Verify(provider, incidentId);
        Assert.False(stillHot.Safe);
        Assert.True(stillHot.LinkedRuleSuperseded);
        Assert.Contains("satisfies the active rule that superseded", stillHot.Reason);

        // Only a rule for another risk type remains: nothing replaces the linked FIRE rule
        await Task.Delay(TimeSpan.FromSeconds(1.1));
        await ReplaceZoneRule(provider, site, "GAS_LEAK", 30m);
        await Heartbeat(provider, site.DeviceId);
        await Measure(provider, site.DeviceId, 20m);
        var noReplacement = await Verify(provider, incidentId);
        Assert.False(noReplacement.Safe);
        Assert.Contains("no active rule", noReplacement.Reason);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(provider, s => s.Handle(new ResolveIncidentAsCurrentUserCommand(OrganizationId, incidentId, Volunteer, "x"))));
    }

    private static async Task<(string Alert, string Zone)> AlertAndZoneStatus(ServiceProvider provider, Site site)
    {
        await using var scope = provider.CreateAsyncScope();
        var alerts = (await scope.ServiceProvider.GetRequiredService<IAlertQueryService>()
            .Handle(new GetAlertsQuery(OrganizationId, null, site.ZoneId, null, null, null))).ToList();
        var statuses = await scope.ServiceProvider.GetRequiredService<AlertOperationalStatusService>()
            .ResolveAsync(alerts, DateTimeOffset.UtcNow);
        var zone = await scope.ServiceProvider.GetRequiredService<IMonitoringQueryService>()
            .Handle(new GetZoneMonitoringStatusQuery(OrganizationId, site.ZoneId));
        return (statuses.Values.Distinct().Single(), zone!.ConditionCode);
    }

    [Fact]
    public void SafeVerificationExpires()
    {
        var incident = Incident.Create(OrganizationId, new ZoneId(Guid.NewGuid()), ERiskType.Fire, ERiskLevel.Critical, Guid.NewGuid());
        incident.AssignCurrentUser(Volunteer);
        var verification = incident.RecordSafetyVerification(Volunteer, true, "safe", null, null, 9m, DateTimeOffset.UtcNow, null);

        Assert.True(incident.HasValidSafetyVerification(verification.VerifiedAt.AddMinutes(9)));
        Assert.False(incident.HasValidSafetyVerification(verification.VerifiedAt + Incident.SafetyVerificationValidity + TimeSpan.FromSeconds(1)));
    }

    private sealed record Site(Guid BuildingId, Guid ZoneId, Guid OtherZoneId, Guid DeviceId);

    private static ServiceProvider BuildServices(IsolatedMySql database)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RiskDetectionSettings:CorrelationWindowMinutes"] = "30",
            ["RiskDetectionSettings:RaiseAlerts"] = "true",
            ["ConnectivitySettings:HeartbeatTimeoutSeconds"] = "120",
            ["ConnectivitySettings:RaiseDisconnectionAlerts"] = "false",
            ["MonitoringSettings:MeasurementMaxAgeSeconds"] = "300"
        }).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options => options.UseMySQL(database.ConnectionString));
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddDeviceManagementContextServices();
        services.AddBuildingManagementContextServices();
        services.AddIncidentManagementContextServices();
        services.AddRiskDetectionContextServices();
        services.AddAlertManagementContextServices();
        services.AddConnectivityManagementContextServices();
        services.AddMonitoringContextServices();
        return services.BuildServiceProvider();
    }

    private static async Task<Site> SeedSite(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var buildings = scope.ServiceProvider.GetRequiredService<IBuildingCommandService>();
        var building = await buildings.Handle(new RegisterBuildingCommand(OrganizationId, "UPC-LAB", "Laboratorios", null,
            new BuildingAddress("Av. Prolongación Primavera 2390", "Santiago de Surco", "Lima", "PE")));
        building = await buildings.Handle(new AddZoneToBuildingCommand(OrganizationId, building.Id, "LAB2", "laboratorio2", null, null));
        building = await buildings.Handle(new AddZoneToBuildingCommand(OrganizationId, building.Id, "LAB3", "laboratorio3", null, null));
        var zone = building.Zones.Single(z => z.Name == "laboratorio2").Id;
        var other = building.Zones.Single(z => z.Name == "laboratorio3").Id;

        var devices = scope.ServiceProvider.GetRequiredService<IDeviceCommandService>();
        var device = await devices.Handle(new RegisterDeviceCommand(OrganizationId, "ESP32_RESQ_01", "ESP32", null,
            new DeviceSpecifications("Espressif", "ESP32", null), new DeviceAssignment(building.Id, zone), null,
            [new CapabilityDefinition("TEMPERATURE_C", ECapabilityKind.Measurement, "C"), new CapabilityDefinition("HUMIDITY", ECapabilityKind.Measurement, "PERCENT")]));
        await devices.Handle(new ChangeDeviceAdministrativeStatusCommand(OrganizationId, device!.Id, EDeviceAdministrativeStatus.Active));

        await scope.ServiceProvider.GetRequiredService<IDetectionRuleCommandService>().Handle(new ConfigureDetectionRuleCommand(
            OrganizationId, "FIRE", "Critical", "TEMPERATURE_C", EComparisonOperator.GreaterThan, 12m, zone));
        return new Site(building.Id, zone, other, device.Id);
    }

    private static async Task<Guid> RaiseCriticalIncident(ServiceProvider provider, Site site)
    {
        await Measure(provider, site.DeviceId, 27.5m);
        await using var scope = provider.CreateAsyncScope();
        var incidents = await scope.ServiceProvider.GetRequiredService<IIncidentQueryService>()
            .Handle(new GetHistoricalIncidentsQuery(OrganizationId, site.ZoneId, null, null, null));
        return Assert.Single(incidents).Id.Value;
    }

    private static Task Measure(ServiceProvider provider, Guid deviceId, decimal celsius) =>
        MeasureVariable(provider, deviceId, "TEMPERATURE_C", celsius, "C");

    private static async Task MeasureVariable(ServiceProvider provider, Guid deviceId, string variable, decimal value, string unit)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMonitoringCommandService>().Handle(
            new RecordMeasurementCommand(OrganizationId, deviceId, variable, value, unit, NextTimestamp()));
    }

    private static async Task Heartbeat(ServiceProvider provider, Guid deviceId)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IConnectivityContextFacade>()
            .RegisterDeviceHeartbeatAsync(OrganizationId, deviceId, NextTimestamp(), -60);
    }

    // Strictly increasing whole seconds, so ordering survives second-precision columns
    private static DateTimeOffset _clock = DateTimeOffset.UtcNow.AddMinutes(-2);
    private static DateTimeOffset NextTimestamp()
    {
        var next = DateTimeOffset.UtcNow.AddSeconds(-60);
        next = new DateTimeOffset(next.Ticks - next.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        _clock = next > _clock ? next : _clock.AddSeconds(1);
        return _clock;
    }

    private static async Task<T> Run<T>(ServiceProvider provider, Func<IIncidentCommandService, Task<T>> action)
    {
        await using var scope = provider.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<IIncidentCommandService>());
    }

    private static async Task<Guid> LinkedRuleId(ServiceProvider provider, Guid incidentId)
    {
        var incident = await Load(provider, incidentId);
        await using var scope = provider.CreateAsyncScope();
        var detection = await scope.ServiceProvider.GetRequiredService<IRiskDetectionQueryService>()
            .Handle(new GetRiskDetectionEvidenceQuery(OrganizationId, incident.RiskDetectionId!.Value));
        return detection!.RuleId;
    }

    /// <summary>Mirrors PUT /monitoring/zones/{id}/profile: deactivate every zone rule, then configure the new one.</summary>
    private static async Task<Guid> ReplaceZoneRule(ServiceProvider provider, Site site, string riskType, decimal threshold)
    {
        await using var scope = provider.CreateAsyncScope();
        var rules = scope.ServiceProvider.GetRequiredService<IDetectionRuleCommandService>();
        var repository = scope.ServiceProvider.GetRequiredService<IDetectionRuleRepository>();
        foreach (var existing in await repository.FindByZoneAsync(OrganizationId, site.ZoneId))
            await rules.Handle(new ChangeDetectionRuleStatusCommand(OrganizationId, existing.Id, false));
        var created = await rules.Handle(new ConfigureDetectionRuleCommand(
            OrganizationId, riskType, "Critical", "TEMPERATURE_C", EComparisonOperator.GreaterThan, threshold, site.ZoneId));
        return created.Id;
    }

    private static Task<IncidentSafetyVerification> Verify(ServiceProvider provider, Guid incidentId) =>
        Run(provider, s => s.Handle(new VerifyIncidentSafetyCommand(OrganizationId, incidentId, Volunteer)));

    private static async Task<Incident> Load(ServiceProvider provider, Guid incidentId)
    {
        await using var scope = provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IIncidentQueryService>()
            .Handle(new GetIncidentByIdQuery(OrganizationId, incidentId)))!;
    }
}
