using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WhyFi;

/// `WhyFi.exe --self-test`, run by CI on the packaged app: runs a canned sweep through the Swift bridge, renders
/// the real main window from the result (so the Windows App SDK runtime and every view load), opens the Wi-Fi
/// API (so its bindings resolve), and exits 0 on success. Needs no Wi-Fi. Writes what it did to
/// %TEMP%\whyfi.log, since a GUI app has no console.
static class SelfTest
{
    static readonly string LogPath = Path.Combine(Path.GetTempPath(), "whyfi.log");

    public static void Log(string line) =>
        File.AppendAllText(LogPath, $"{DateTimeOffset.Now:O} {line}{Environment.NewLine}");

    public static Window Run()
    {
        Window window = new Window { Content = new TextBlock { Text = "WhyFi self-test" } };
        var code = 0;
        try
        {
            var state = Check();
            var main = new MainWindow(startLoops: false);
            main.Show(state);
            main.Activate();
            window = main;
            Log("main window rendered");
            CheckWlanBindings();
            Log("PASS");
        }
        catch (Exception e)
        {
            Log($"FAIL: {e}");
            code = 1;
        }
        // The generated entry point has no exit code to return, so leave directly.
        Environment.Exit(code);
        return window;
    }

    /// Opening the Wi-Fi API resolves its P/Invoke bindings. The CI runner has no Wi-Fi (the WLAN service may not
    /// even run), so a ScanException is fine; a missing entry point or marshalling failure is not.
    static void CheckWlanBindings()
    {
        try
        {
            using var scanner = new WlanScanner();
            scanner.TryReadConnection(out _);
            Log("Wi-Fi API opened");
        }
        catch (ScanException e)
        {
            Log($"Wi-Fi API reachable, no Wi-Fi here: {e.Message}");
        }
    }

    static StateDoc Check()
    {
        var oui = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "oui.tsv"));
        Expect(oui.Length > 100_000, $"OUI table looks truncated ({oui.Length} chars)");
        using var bridge = new BridgeSession(oui);
        var now = DateTimeOffset.UtcNow;
        var host = now.UtcDateTime.ToFileTimeUtc();
        // VHT 80 MHz on 36–48, with a BSS Load element: 3 stations.
        byte[] ies = [61, 22, 36, 5, .. new byte[20], 192, 3, 1, 42, 0, 11, 5, 3, 0, 51, 0, 0];
        var entries = new[]
        {
            new RawBss("02:00:00:00:00:01", "SelfTest", -50, 5180, 100, host, 8, ies),
            new RawBss("02:00:00:00:00:02", null, -70, 2437, 100, host, 7, []),
        };
        var sweep = SweepBuilder.Build(entries, new Dictionary<string, string> { ["SelfTest"] = "WPA2" }, now.AddSeconds(-1), now);
        var (accepted, rejected) = bridge.ApplySweep(sweep.Json);
        Expect(accepted == 2 && rejected == 0, $"accepted {accepted}, rejected {rejected}");
        bridge.UpdateLink("SelfTest", "02:00:00:00:00:01");
        bridge.SetOptions("now", includeDFS: true, excludeOwn: false);

        var s = bridge.State();
        var n = s.Networks.SingleOrDefault(x => x.Bssid == "02:00:00:00:00:01");
        Expect(n != null, "network missing from state");
        Expect(n!.WidthMHz == 80 && n.StationCount == 3 && n.IsOwn, $"network decoded wrong: {n}");
        Expect(ViewLogic.Ranking(s, "ghz5", 80).Count > 0, "no 5 GHz 80 MHz ranking");
        Log($"bridge OK: {s.Networks.Count} networks, {s.Rankings.Count} rankings, OUI table {oui.Length} chars");
        return s;
    }

    static void Expect(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
    }
}
