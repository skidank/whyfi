using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WhyFi;

// The state document from WhyFiBridge.dll (schema v1, docs/design/windows-app.md).

public sealed record ScoreDoc(
    string Band, int Primary, int WidthMHz, string RangeLabel, double LowMHz, double HighMHz,
    double NoiseRiseDB, double? PeakNoiseRiseDB, int Contenders, double? Utilization, int Overlapping,
    bool IsDFS, bool IsPSC, string Grade, int Samples);

public sealed record NetworkDoc(
    string Bssid, string? Ssid, string DisplaySSID, string? Vendor, string Band, int Primary, int WidthMHz,
    string RangeLabel, double LowMHz, double HighMHz, int Rssi, double SmoothedRSSI, string Generation,
    string Security, int? StationCount, double? Utilization, bool IsOwn, bool IsStale, bool IsReported,
    string? ReportedBy, double FirstSeen, double LastSeen);

public sealed record RankingDoc(string Band, int WidthMHz, List<ScoreDoc> Scores);

public sealed record StripDoc(string Band, List<ScoreDoc> Scores);

public sealed record StateDoc(
    int Version, int SweepCount, double? LastSweep, int WindowSamples, double NoiseFloorDBm,
    List<string> OwnBSSIDs, List<NetworkDoc> Networks, List<RankingDoc> Rankings, List<StripDoc> ChannelScores);

public sealed class BridgeException(string message) : Exception(message);

/// The bridge's band ids and how to show them.
public static class Bands
{
    public static readonly string[] All = ["ghz2_4", "ghz5", "ghz6"];

    public static string Label(string id) => id switch
    {
        "ghz2_4" => "2.4 GHz",
        "ghz5" => "5 GHz",
        "ghz6" => "6 GHz",
        _ => id,
    };
}

/// Score windows: the bridge's ids and the Mac app's labels.
public static class ScoreWindows
{
    public static readonly (string Id, string Label)[] All =
        [("now", "Now"), ("fiveMinutes", "5 min"), ("fifteenMinutes", "15 min"), ("hour", "1 hour"), ("session", "Whole session")];
}

public static class BridgeJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// Parses a bridge reply: throws BridgeException with the bridge's message for an error document,
    /// or when the version isn't one this app reads.
    public static JsonElement CheckReply(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement.Clone();
        if (root.TryGetProperty("error", out var err)) throw new BridgeException(err.GetString() ?? "Unknown bridge error.");
        if (!root.TryGetProperty("version", out var v) || v.GetInt32() != 1)
            throw new BridgeException($"Unexpected bridge reply version: {json[..Math.Min(json.Length, 80)]}");
        return root;
    }

    public static StateDoc ParseState(string json)
    {
        CheckReply(json);
        return JsonSerializer.Deserialize<StateDoc>(json, Options) ?? throw new BridgeException("Empty state document.");
    }
}

/// A scoring session in WhyFiBridge.dll. Not thread-safe: the bridge requires every call for one session
/// to come from one thread (the UI thread), and Dispose only after the last call has returned.
public sealed partial class BridgeSession : IDisposable
{
    const string Dll = "WhyFiBridge";

    [LibraryImport(Dll, EntryPoint = "whyfi_create", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr Create(string? ouiTSV);

    [LibraryImport(Dll, EntryPoint = "whyfi_destroy")]
    private static partial void Destroy(IntPtr handle);

    [LibraryImport(Dll, EntryPoint = "whyfi_apply_sweep", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr ApplySweepNative(IntPtr handle, string json);

    [LibraryImport(Dll, EntryPoint = "whyfi_update_link", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr UpdateLinkNative(IntPtr handle, string json);

    [LibraryImport(Dll, EntryPoint = "whyfi_set_options", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr SetOptionsNative(IntPtr handle, string json);

    [LibraryImport(Dll, EntryPoint = "whyfi_state")]
    private static partial IntPtr StateNative(IntPtr handle);

    [LibraryImport(Dll, EntryPoint = "whyfi_free")]
    private static partial void Free(IntPtr s);

    IntPtr _handle;

    public BridgeSession(string? ouiTSV) => _handle = Create(ouiTSV);

    /// Copies and frees a string the bridge returned.
    static string Take(IntPtr p)
    {
        if (p == IntPtr.Zero) throw new BridgeException("The bridge returned nothing.");
        try { return Marshal.PtrToStringUTF8(p) ?? ""; }
        finally { Free(p); }
    }

    IntPtr Handle => _handle != IntPtr.Zero ? _handle : throw new ObjectDisposedException(nameof(BridgeSession));

    /// Applies a sweep; returns (accepted, rejected) observation counts.
    public (int Accepted, int Rejected) ApplySweep(string sweepJson)
    {
        var r = BridgeJson.CheckReply(Take(ApplySweepNative(Handle, sweepJson)));
        return (r.GetProperty("accepted").GetInt32(), r.GetProperty("rejected").GetInt32());
    }

    public void UpdateLink(string? ssid, string? bssid) =>
        BridgeJson.CheckReply(Take(UpdateLinkNative(Handle, JsonSerializer.Serialize(new { version = 1, ssid, bssid }))));

    public void SetOptions(string scoreWindow, bool includeDFS, bool excludeOwn) =>
        BridgeJson.CheckReply(Take(SetOptionsNative(Handle,
            JsonSerializer.Serialize(new { version = 1, scoreWindow, includeDFS, excludeOwn }))));

    public StateDoc State() => BridgeJson.ParseState(Take(StateNative(Handle)));

    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;
        Destroy(_handle);
        _handle = IntPtr.Zero;
    }
}
