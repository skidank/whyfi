namespace WhyFi;

/// Decisions the Windows UI makes, kept out of the views so they can be tested.
public static class ViewLogic
{
    /// Bands to offer: those where any network has been heard. Windows can't say which bands the card supports,
    /// so a band appears once the card has heard something on it (docs/design/windows-app.md, "Bands shown").
    public static List<string> HeardBands(StateDoc s) =>
        Bands.All.Where(b => s.Networks.Any(n => n.Band == b && !n.IsReported)).ToList();

    /// The band to show: the user's pick while still heard, else the connected network's, else 5 GHz, else the first.
    public static string? ChooseBand(IReadOnlyList<string> heard, string? chosen, string? connectedBand)
    {
        if (chosen != null && heard.Contains(chosen)) return chosen;
        if (connectedBand != null && heard.Contains(connectedBand)) return connectedBand;
        if (heard.Contains("ghz5")) return "ghz5";
        return heard.FirstOrDefault();
    }

    public static readonly Dictionary<string, int> DefaultWidth = new() { ["ghz2_4"] = 20, ["ghz5"] = 80, ["ghz6"] = 160 };

    /// The Mac app's rule: the chosen width if ranked, else the widest ranked one below it, else the narrowest.
    public static int Width(int wanted, IReadOnlyList<int> available)
    {
        if (available.Count == 0 || available.Contains(wanted)) return wanted;
        var below = available.Where(w => w < wanted).ToList();
        return below.Count > 0 ? below.Max() : available.Min();
    }

    public static List<int> RankedWidths(StateDoc s, string band) =>
        s.Rankings.Where(r => r.Band == band).Select(r => r.WidthMHz).Order().ToList();

    public static List<ScoreDoc> Ranking(StateDoc s, string band, int width) =>
        s.Rankings.FirstOrDefault(r => r.Band == band && r.WidthMHz == width)?.Scores ?? [];

    /// `skipped`: networks in the last sweep the core couldn't place (unknown frequency or implausible signal).
    /// Shown so a driver quirk that hides networks is visible rather than silent.
    public static string Status(StateDoc? s, DateTimeOffset now, int skipped = 0)
    {
        if (s?.LastSweep is not { } last) return "Scanning…";
        var ago = Math.Max(0, (int)(now.ToUnixTimeMilliseconds() / 1000.0 - last));
        var text = $"Sweep {s.SweepCount} · {ago} s ago";
        return skipped > 0 ? $"{text} · {skipped} network{(skipped == 1 ? "" : "s")} skipped (unknown channel)" : text;
    }

    public static string Rate(long kbps) => kbps <= 0 ? "—" : $"{kbps / 1000.0:0.#} Mbps";
}

/// What the scan loop does after each scan.
public sealed class ScanPolicy
{
    /// Sweeps in a row with no fresh entries before the app says so.
    public const int EmptyBeforeWarning = 3;
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan ErrorRetry = TimeSpan.FromSeconds(5);

    int _emptyInARow;

    /// True when the latest scans keep coming back with nothing fresh (a driver with odd timestamps, or no networks).
    public bool ShowNoFreshResults => _emptyInARow >= EmptyBeforeWarning;

    /// Whether to apply this sweep; one with no fresh entries is treated like the Mac's cache hits and skipped.
    public bool ShouldApply(int fresh)
    {
        _emptyInARow = fresh == 0 ? _emptyInARow + 1 : 0;
        return fresh > 0;
    }

    public static TimeSpan WaitAfter(TimeSpan scanDuration)
    {
        var rest = Interval - scanDuration;
        return rest < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : rest;
    }
}
