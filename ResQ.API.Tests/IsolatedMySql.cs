using Microsoft.EntityFrameworkCore;
using ResQ.API.Shared.Infrastructure.Persistence.EFC.Configuration;
using Xunit;

namespace ResQ.API.Tests;

/// <summary>
/// Runs only when RESQ_TEST_MYSQL points to a disposable local MySQL server, for example
/// "server=127.0.0.1;port=3399;user=root". Never point it at a shared or production server.
/// </summary>
public sealed class MySqlFactAttribute : FactAttribute
{
    public MySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(IsolatedMySql.EnvironmentVariable)))
            Skip = $"Set {IsolatedMySql.EnvironmentVariable} to a disposable local MySQL server to run persistence tests.";
    }
}

/// <summary>
/// Creates a uniquely named throw-away database on a local server and drops only that database afterwards.
/// </summary>
public sealed class IsolatedMySql : IDisposable
{
    public const string EnvironmentVariable = "RESQ_TEST_MYSQL";
    private const string DatabasePrefix = "resq_it_";

    public string ConnectionString { get; }

    public IsolatedMySql()
    {
        var server = Environment.GetEnvironmentVariable(EnvironmentVariable)!.Trim().TrimEnd(';');
        var host = server.Split(';')
            .Select(part => part.Split('=', 2))
            .Where(pair => pair.Length == 2 && pair[0].Trim().Equals("server", StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair[1].Trim())
            .FirstOrDefault();

        if (host is not ("127.0.0.1" or "localhost" or "::1"))
            throw new InvalidOperationException($"{EnvironmentVariable} must target a local disposable server.");
        if (server.Contains("database=", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{EnvironmentVariable} must not name a database.");

        ConnectionString = $"{server};database={DatabasePrefix}{Guid.NewGuid():N}";
        using var context = CreateContext();
        context.Database.EnsureCreated();
    }

    public AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseMySQL(ConnectionString).Options);

    public void Dispose()
    {
        using var context = CreateContext();
        if (context.Database.GetDbConnection().Database.StartsWith(DatabasePrefix, StringComparison.Ordinal))
            context.Database.EnsureDeleted();
    }
}
