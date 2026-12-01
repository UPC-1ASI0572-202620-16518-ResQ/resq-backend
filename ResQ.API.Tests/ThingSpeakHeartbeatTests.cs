using ResQ.API.Connectivity_Management.Domain.Model.Aggregates;
using ResQ.API.Connectivity_Management.Domain.Model.ValueObjects;
using ResQ.API.Monitoring.Infrastructure.ThingSpeak;
using Xunit;

namespace ResQ.API.Tests;

public sealed class ThingSpeakHeartbeatTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private static ThingSpeakFeedEntry Entry(long id, DateTimeOffset createdAt, decimal? rssi = -61m) =>
        new(id, createdAt, [512m, 27.5m, rssi, 0m, 0m, 55m]);

    [Fact]
    public void RecentNewPublicationCountsAsHeartbeat()
    {
        Assert.True(ThingSpeakHeartbeatPolicy.IsFreshPublication(Entry(11, Now.AddSeconds(-25)), 10, Now, Timeout));
    }

    [Theory]
    [InlineData(10, -25)]   // already used (repeated entry)
    [InlineData(9, -25)]    // older entry id (historical)
    [InlineData(11, -121)]  // stale publication
    [InlineData(11, 31)]    // dated in the future beyond the tolerated skew
    public void HistoricalRepeatedStaleOrFutureEntriesAreRejected(long entryId, int secondsFromNow)
    {
        Assert.False(ThingSpeakHeartbeatPolicy.IsFreshPublication(
            Entry(entryId, Now.AddSeconds(secondsFromNow)), 10, Now, Timeout));
    }

    [Theory]
    [InlineData("-61", -61)]
    [InlineData(null, null)]
    [InlineData("-12.5", null)]
    [InlineData("5", null)]
    [InlineData("-130", null)]
    public void UsesOnlyPlausibleReportedRssi(string? reported, int? expected)
    {
        var value = reported is null ? (decimal?)null : decimal.Parse(reported, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, ThingSpeakHeartbeatPolicy.ReadRssi(Entry(1, Now, value)));
    }

    [Fact]
    public void OlderHeartbeatDoesNotReviveATimedOutConnection()
    {
        var connection = SensorConnection.Open(Guid.NewGuid(), Guid.NewGuid(), Now, SignalStrength.Create(-60));
        Assert.True(connection.MarkAsTimedOut(Now.AddSeconds(200), Timeout));

        connection.RegisterHeartbeat(Now.AddSeconds(-5), null);

        Assert.Equal(EConnectionStatus.Timeout, connection.Status);
        Assert.Equal(Now, connection.LastHeartbeat);
        Assert.Single(connection.Heartbeats);
    }

    [Fact]
    public void NewerHeartbeatBringsConnectionBackOnline()
    {
        var connection = SensorConnection.Open(Guid.NewGuid(), Guid.NewGuid(), Now, null);
        connection.MarkAsTimedOut(Now.AddSeconds(200), Timeout);

        connection.RegisterHeartbeat(Now.AddSeconds(220), SignalStrength.Create(-58));

        Assert.Equal(EConnectionStatus.Online, connection.Status);
        Assert.Equal(Now.AddSeconds(220), connection.LastHeartbeat);
        Assert.Equal(2, connection.Heartbeats.Count);
    }
}
