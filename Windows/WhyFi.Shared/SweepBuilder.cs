using System.Text.Json;
using System.Text.Json.Serialization;

namespace WhyFi;

/// Turns one scan's raw BSS list into the bridge's sweep document (schema v1, docs/design/windows-app.md).
/// All interpretation (channels, widths, scoring) happens in the core; this only filters and reshapes.
public static class SweepBuilder
{
    public sealed record Result(string Json, int Fresh, int Stale);

    sealed record Observation(
        [property: JsonPropertyName("bssid")] string Bssid,
        [property: JsonPropertyName("ssid")] string? Ssid,
        [property: JsonPropertyName("rssi")] int Rssi,
        [property: JsonPropertyName("frequencyMHz")] int FrequencyMHz,
        [property: JsonPropertyName("beaconInterval")] int BeaconInterval,
        [property: JsonPropertyName("security")] string? Security,
        [property: JsonPropertyName("ieData")] string? IeData);

    sealed record Sweep(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("time")] double Time,
        [property: JsonPropertyName("observations")] List<Observation> Observations);

    /// Builds a sweep from the entries received after `scanStarted`. Drivers may keep departed APs in the list
    /// with their old host timestamps; dropping those lets the core's staleness tracking age them out.
    public static Result Build(IEnumerable<RawBss> entries, IReadOnlyDictionary<string, string> securityBySsid,
                               DateTimeOffset scanStarted, DateTimeOffset now)
    {
        var cutoff = scanStarted.UtcDateTime.ToFileTimeUtc();
        var fresh = new List<Observation>();
        var stale = 0;
        foreach (var e in entries)
        {
            if (e.HostTimestamp < cutoff) { stale++; continue; }
            var security = e.Ssid is { } s && securityBySsid.TryGetValue(s, out var label) ? label : null;
            fresh.Add(new Observation(e.Bssid, e.Ssid, e.Rssi, e.FrequencyMHz, e.BeaconInterval, security,
                                      e.IeData.Length > 0 ? Convert.ToBase64String(e.IeData) : null));
        }
        var doc = new Sweep(1, now.ToUnixTimeMilliseconds() / 1000.0, fresh);
        return new Result(JsonSerializer.Serialize(doc), fresh.Count, stale);
    }
}
