using Microsoft.EntityFrameworkCore;
using ResQ.API.Incident_Management.Domain.Model.Aggregates;
using ResQ.API.Shared.Infrastructure.Persistence.EFC.Configuration;
using Xunit;

namespace ResQ.API.Tests;

public sealed class IncidentEfSchemaTests
{
    [Theory]
    [InlineData(typeof(IncidentHumanAction), "incident_human_actions")]
    [InlineData(typeof(IncidentSafetyVerification), "incident_safety_verifications")]
    public void IncidentForeignKeysMatchIncrementalSchema(Type entityType, string tableName)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseMySQL("server=localhost;database=model_only;user=model")
            .Options;
        using var context = new AppDbContext(options);

        var table = Assert.Single(context.Model.GetRelationalModel().Tables, table => table.Name == tableName);
        var constraint = Assert.Single(table.ForeignKeyConstraints);

        Assert.Equal("incidents", constraint.PrincipalTable.Name);
        Assert.Equal("incident_id", Assert.Single(constraint.Columns).Name);
        Assert.DoesNotContain(table.Columns, column => column.Name == "IncidentId");
        Assert.Equal(tableName, context.Model.FindEntityType(entityType)!.GetTableName());
    }
}
