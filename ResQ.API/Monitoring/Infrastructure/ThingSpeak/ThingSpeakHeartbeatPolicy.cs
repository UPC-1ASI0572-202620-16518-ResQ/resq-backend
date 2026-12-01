namespace ResQ.API.Monitoring.Infrastructure.ThingSpeak;

/// <summary>
/// Decides when a ThingSpeak feed entry proves that the device is connected right now.
/// Only new, recent publications count: historical, repeated, stale or future-dated entries never do.
/// </summary>
public static class ThingSpeakHeartbeatPolicy
{
    /// <summary>Tolerated clock difference between ThingSpeak and this server.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromSeconds(30);

    private const int RssiFieldIndex = 2; // field3 = WIFI_RSSI

    public static bool IsFreshPublication(
        ThingSpeakFeedEntry entry, long lastHeartbeatEntryId, DateTimeOffset now, TimeSpan maximumAge)
    {
        if (entry.EntryId <= lastHeartbeatEntryId) return false;
        if (entry.CreatedAt > now + MaxClockSkew) return false;
        return now - entry.CreatedAt <= maximumAge;
    }

    /// <summary>Real WIFI_RSSI reported in the entry, when it is a plausible dBm value.</summary>
    public static int? ReadRssi(ThingSpeakFeedEntry entry)
    {
        if (entry.Fields.Count <= RssiFieldIndex || entry.Fields[RssiFieldIndex] is not { } value) return null;
        if (value != decimal.Truncate(value) || value < -100 || value > 0) return null;
        return (int)value;
    }
}
