using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Graphics;

namespace WhyFi;

/// Phase 1 window: options bar, recommendation strip, network table, channel ranking and connection panel.
/// Glue only: it runs the scan loop, passes data between the scanner and the bridge, and draws the state.
public sealed class MainWindow : Window
{
    readonly BridgeSession _bridge;
    readonly ScanPolicy _policy = new();
    readonly CancellationTokenSource _stop = new();
    WlanScanner? _scanner;
    StateDoc? _state;
    RawConnection? _connection;
    List<RawBss> _lastEntries = [];
    string? _band;
    readonly Dictionary<string, int> _width = new(ViewLogic.DefaultWidth);
    bool _paused;

    // Controls
    readonly ComboBox _bandBox = new() { MinWidth = 110 };
    readonly ComboBox _windowBox = new() { MinWidth = 130 };
    readonly CheckBox _dfs = new() { Content = "Include DFS", IsChecked = true };
    readonly CheckBox _excludeOwn = new() { Content = "Ignore my network", IsChecked = true };
    readonly ToggleButton _pause = new() { Content = "Pause" };
    readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 };
    readonly InfoBar _info = new() { IsClosable = false };
    readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    readonly TextBlock _stripTitle = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly ListView _networks = new() { SelectionMode = ListViewSelectionMode.None };
    readonly ListView _ranking = new() { SelectionMode = ListViewSelectionMode.None };
    readonly TextBlock _rankingTitle = new() { FontWeight = FontWeights.SemiBold };
    readonly StackPanel _connectionPanel = new() { Spacing = 4 };

    static readonly (string Header, double Width)[] NetworkColumns =
    [
        ("Network", 170), ("BSSID", 140), ("Vendor", 120), ("Band", 64), ("Channel", 80), ("Width", 56),
        ("Signal", 60), ("Generation", 84), ("Security", 110), ("Clients", 56), ("Util.", 56),
    ];

    static readonly (string Header, double Width)[] RankingColumns =
    [
        ("#", 28), ("Channel", 90), ("Grade", 48), ("Rise", 60), ("Peak", 60), ("Busy APs", 66), ("Util.", 56), ("", 50),
    ];

    /// `startLoops: false` is for the self-test, which renders a canned state without scanning.
    public MainWindow(bool startLoops = true)
    {
        Title = "WhyFi";
        AppWindow.Resize(new SizeInt32(1400, 860));
        string? oui = null;
        try { oui = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "oui.tsv")); }
        catch (Exception e) { _ouiError = $"Vendor names unavailable: couldn't read oui.tsv ({e.Message})."; }
        _bridge = new BridgeSession(oui);
        Content = BuildLayout();
        HideInfo();
        Closed += (_, _) =>
        {
            _stop.Cancel();
            _scanner?.Dispose();
            // The scan loop runs on the UI thread and checks _stop before every bridge call, so no call is in flight.
            _bridge.Dispose();
        };
        if (!startLoops) return;
        _ = ScanLoop();
        _ = LinkLoop();
    }

    readonly string? _ouiError;
    int _lastRejected;

    /// Renders a state without scanning (self-test).
    public void Show(StateDoc state)
    {
        _state = state;
        Render();
    }

    UIElement BuildLayout()
    {
        foreach (var (id, label) in ScoreWindows.All) _windowBox.Items.Add(new ComboBoxItem { Content = label, Tag = id });
        _windowBox.SelectedIndex = 2;   // 15 min, as on the Mac
        _bandBox.SelectionChanged += (_, _) =>
        {
            if (_bandBox.SelectedItem is ComboBoxItem { Tag: string b } && b != _band) { _band = b; Render(); }
        };
        _windowBox.SelectionChanged += (_, _) => PushOptions();
        _dfs.Click += (_, _) => PushOptions();
        _excludeOwn.Click += (_, _) => PushOptions();
        _pause.Click += (_, _) => { _paused = _pause.IsChecked == true; _pause.Content = _paused ? "Resume" : "Pause"; };

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Padding = new Thickness(12, 8, 12, 8) };
        bar.Children.Add(_bandBox);
        bar.Children.Add(new TextBlock { Text = "Score over", VerticalAlignment = VerticalAlignment.Center });
        bar.Children.Add(_windowBox);
        bar.Children.Add(_dfs);
        bar.Children.Add(_excludeOwn);
        bar.Children.Add(_pause);
        bar.Children.Add(_status);

        var stripRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Padding = new Thickness(12, 4, 12, 8) };
        stripRow.Children.Add(_stripTitle);
        stripRow.Children.Add(_strip);

        var right = new StackPanel { Spacing = 8, Padding = new Thickness(8, 0, 12, 12) };
        right.Children.Add(_rankingTitle);
        right.Children.Add(Header(RankingColumns));
        _ranking.MaxHeight = 420;
        right.Children.Add(_ranking);
        right.Children.Add(new TextBlock { Text = "Connection", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) });
        right.Children.Add(_connectionPanel);

        var left = new Grid { Padding = new Thickness(12, 0, 8, 12) };
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = Header(NetworkColumns);
        left.Children.Add(header);
        Grid.SetRow(_networks, 1);
        left.Children.Add(_networks);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(500) });
        body.Children.Add(new ScrollViewer { Content = left, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var rightScroll = new ScrollViewer { Content = right };
        Grid.SetColumn(rightScroll, 1);
        body.Children.Add(rightScroll);

        var root = new Grid();
        foreach (var h in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star) })
            root.RowDefinitions.Add(new RowDefinition { Height = h });
        root.Children.Add(bar);
        Grid.SetRow(_info, 1);
        _info.Margin = new Thickness(12, 0, 12, 4);
        root.Children.Add(_info);
        Grid.SetRow(stripRow, 2);
        root.Children.Add(stripRow);
        Grid.SetRow(body, 3);
        root.Children.Add(body);
        return root;
    }

    static Grid Row((string Header, double Width)[] columns, IReadOnlyList<string> cells, double opacity = 1, bool bold = false)
    {
        var g = new Grid { Opacity = opacity, Padding = new Thickness(4, 0, 4, 0) };
        for (var i = 0; i < columns.Length; i++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(columns[i].Width) });
            var t = new TextBlock
            {
                Text = i < cells.Count ? cells[i] : "",
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                Margin = new Thickness(0, 0, 8, 0),
            };
            ToolTipService.SetToolTip(t, t.Text);
            Grid.SetColumn(t, i);
            g.Children.Add(t);
        }
        return g;
    }

    static Grid Header((string Header, double Width)[] columns) =>
        Row(columns, columns.Select(c => c.Header).ToList(), 0.7, bold: true);

    void ShowInfo(InfoBarSeverity severity, string message, string? settingsButton = null)
    {
        _info.Severity = severity;
        _info.Message = message;
        _info.ActionButton = settingsButton == null ? null : new Button
        {
            Content = settingsButton,
            Command = new OpenLocationSettings(),
        };
        var exp = Environment.GetEnvironmentVariable("WHYFI_EXP");
        SelfTest.Log($"TRACE ShowInfo exp={exp}");
        if (exp == "noicon") _info.IsIconVisible = false;
        if (exp == "informational") _info.Severity = InfoBarSeverity.Informational;
        if (exp == "noopen") return;
        _info.IsOpen = true;
        SelfTest.Log("TRACE IsOpen set");
    }

    /// Clears scan messages; a missing vendor table stays reported.
    void HideInfo()
    {
        if (_ouiError != null) ShowInfo(InfoBarSeverity.Warning, _ouiError);
        else _info.IsOpen = false;
    }

    sealed class OpenLocationSettings : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public async void Execute(object? parameter) =>
            await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:privacy-location"));
    }

    // MARK: - Loops (all on the UI thread; native calls go to worker threads and come back here)

    const string LocationMessage =
        "WhyFi needs location access to see Wi-Fi networks. Turn on Location services and \"Let desktop apps access your location\". WhyFi never reads your location.";

    void ShowScanError(Exception e)
    {
        if (e is ScanException { Kind: ScanErrorKind.AccessDenied })
            ShowInfo(InfoBarSeverity.Error, LocationMessage, "Open Location settings");
        else
            ShowInfo(InfoBarSeverity.Error, e is ScanException or BridgeException ? e.Message : $"Unexpected error: {e.Message}");
    }

    async Task ScanLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            var wait = ScanPolicy.ErrorRetry;
            try
            {
                if (_scanner == null)
                {
                    _scanner = await Task.Run(() => new WlanScanner());
                    continue;
                }
                if (_paused)
                {
                    await Delay(TimeSpan.FromSeconds(1));
                    continue;
                }
                var result = await Task.Run(() => _scanner.ScanAsync(TimeSpan.FromSeconds(10)));
                if (_stop.IsCancellationRequested) break;
                // Paused while the scan ran: drop it so the frozen scores stay put, as on the Mac.
                if (_paused) continue;
                var sweep = SweepBuilder.Build(result.Entries, result.SecurityBySsid, result.Started, DateTimeOffset.UtcNow);
                _lastEntries = result.Entries;
                if (_policy.ShouldApply(sweep.Fresh))
                {
                    (_, _lastRejected) = _bridge.ApplySweep(sweep.Json);
                    HideInfo();
                }
                else if (_policy.ShowNoFreshResults)
                {
                    ShowInfo(InfoBarSeverity.Warning, result.Entries.Count == 0
                        ? "Windows reports no Wi-Fi networks. Check that Wi-Fi is on."
                        : $"Windows keeps returning old scan results ({result.Entries.Count} networks, none refreshed). The networks shown may be out of date.");
                }
                Refresh();
                wait = ScanPolicy.WaitAfter(result.Duration);
            }
            catch (Exception e)
            {
                // Every failure is shown; the loop keeps retrying so a fixed setting (e.g. location access) takes effect.
                ShowScanError(e);
            }
            await Delay(wait);
        }
    }

    string? _linkError;

    async Task LinkLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            UpdateStatus();
            if (_scanner is { } scanner)
            {
                try
                {
                    var (read, c) = await Task.Run(() => (scanner.TryReadConnection(out var conn), conn));
                    if (_stop.IsCancellationRequested) break;
                    _linkError = null;
                    if (!read) { await Delay(TimeSpan.FromSeconds(2)); continue; }
                    var changed = c?.Ssid != _connection?.Ssid || c?.Bssid != _connection?.Bssid;
                    _connection = c;
                    if (changed)
                    {
                        _bridge.UpdateLink(c?.Ssid, c?.Bssid);
                        Refresh();
                    }
                    else RenderConnection();
                }
                catch (Exception e)
                {
                    _linkError = e.Message;
                    RenderConnection();
                }
            }
            await Delay(TimeSpan.FromSeconds(2));
        }
    }

    async Task Delay(TimeSpan t)
    {
        try { await Task.Delay(t, _stop.Token); }
        catch (TaskCanceledException) { }
    }

    void PushOptions()
    {
        if (_windowBox.SelectedItem is not ComboBoxItem { Tag: string window }) return;
        try
        {
            _bridge.SetOptions(window, _dfs.IsChecked == true, _excludeOwn.IsChecked == true);
            Refresh();
        }
        catch (BridgeException e) { ShowInfo(InfoBarSeverity.Error, e.Message); }
    }

    void Refresh()
    {
        if (_stop.IsCancellationRequested) return;
        _state = _bridge.State();
        Render();
    }

    // MARK: - Rendering

    void UpdateStatus() => _status.Text = ViewLogic.Status(_state, DateTimeOffset.UtcNow, _lastRejected);

    /// Rebuilding a list's items resets its scroll position; this keeps the user where they were.
    static void KeepScroll(ListView list, bool sameView, Action rebuild)
    {
        var sv = FindScrollViewer(list);
        var offset = sameView ? sv?.VerticalOffset ?? 0 : 0;
        rebuild();
        if (sv == null) return;
        if (offset == 0)
        {
            // A different band or width: start at the top.
            if (!sameView) sv.ChangeView(null, 0, null, disableAnimation: true);
            return;
        }
        list.UpdateLayout();
        sv.ChangeView(null, offset, null, disableAnimation: true);
    }

    static ScrollViewer? FindScrollViewer(DependencyObject d)
    {
        if (d is ScrollViewer sv) return sv;
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindScrollViewer(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(d, i)) is { } found) return found;
        return null;
    }

    List<string> _bandBoxBands = [];
    // What each list last showed, so a refresh keeps the scroll position but a band or width switch starts at the top.
    string? _networksShown;
    string? _rankingShown;

    void Render()
    {
        var s = _state;
        UpdateStatus();
        if (s == null) return;

        var heard = ViewLogic.HeardBands(s);
        var connectedBand = s.Networks.FirstOrDefault(n => n.Bssid == _connection?.Bssid)?.Band;
        _band = ViewLogic.ChooseBand(heard, _band, connectedBand);
        if (!heard.SequenceEqual(_bandBoxBands))
        {
            // Rebuilding closes an open dropdown, so only do it when the set of bands changes.
            _bandBoxBands = heard;
            _bandBox.Items.Clear();
            foreach (var b in heard) _bandBox.Items.Add(new ComboBoxItem { Tag = b });
        }
        foreach (ComboBoxItem item in _bandBox.Items)
        {
            var b = (string)item.Tag;
            var text = $"{Bands.Label(b)} ({s.Networks.Count(n => n.Band == b && !n.IsStale)})";
            var changed = item.Content as string != text;
            item.Content = text;
            // The closed box copies the selected item's text only when the selection changes, so re-select an item
            // whose text changed. The SelectionChanged handler ignores the null and the unchanged band.
            if (b == _band && (changed || !ReferenceEquals(_bandBox.SelectedItem, item)) && !_bandBox.IsDropDownOpen)
            {
                _bandBox.SelectedItem = null;
                _bandBox.SelectedItem = item;
            }
        }

        var networksView = _band;
        KeepScroll(_networks, networksView == _networksShown, () =>
        {
            _networks.Items.Clear();
            foreach (var n in s.Networks.Where(n => n.Band == _band).OrderByDescending(n => n.Rssi))
            {
                var cells = new List<string>
                {
                    (n.IsOwn ? "● " : "") + n.DisplaySSID + (n.IsReported ? " (reported)" : ""),
                    n.Bssid, n.Vendor ?? "—", Bands.Label(n.Band), n.RangeLabel, $"{n.WidthMHz}",
                    $"{n.Rssi} dBm", n.Generation, n.Security,
                    n.StationCount?.ToString() ?? "—", n.Utilization is { } u ? $"{u:P0}" : "—",
                };
                _networks.Items.Add(Row(NetworkColumns, cells, n.IsStale ? 0.45 : 1, bold: n.IsOwn));
            }
        });
        _networksShown = networksView;

        RenderRecommendations(s);
        RenderConnection();
    }

    void RenderRecommendations(StateDoc s)
    {
        _strip.Children.Clear();
        if (_band == null)
        {
            _ranking.Items.Clear();
            _stripTitle.Text = "Waiting for the first scan…";
            _rankingTitle.Text = "";
            return;
        }
        var widths = ViewLogic.RankedWidths(s, _band);
        var width = ViewLogic.Width(_width[_band], widths);
        _stripTitle.Text = $"Best {Bands.Label(_band)} channel";
        foreach (var w in widths)
        {
            var best = ViewLogic.Ranking(s, _band, w).FirstOrDefault();
            if (best == null) continue;
            var chip = new ToggleButton
            {
                IsChecked = w == width,
                Content = new TextBlock { Text = $"{w} MHz\n{best.RangeLabel}  ·  {best.Grade}", TextAlignment = TextAlignment.Center },
            };
            var band = _band;
            chip.Click += (_, _) => { _width[band] = w; Render(); };
            _strip.Children.Add(chip);
        }

        var windowLabel = (_windowBox.SelectedItem as ComboBoxItem)?.Tag as string == "now" ? "Noise rise now" : "Average noise rise";
        _rankingTitle.Text = $"{Bands.Label(_band)} · {width} MHz channels, best first ({windowLabel.ToLowerInvariant()}, {s.WindowSamples} sweeps)";
        var shownBand = _band;
        var rankingView = $"{_band}/{width}";
        KeepScroll(_ranking, rankingView == _rankingShown, () =>
        {
            _ranking.Items.Clear();
            var rank = 1;
            foreach (var c in ViewLogic.Ranking(s, shownBand, width))
            {
                var flags = string.Join(" ", new[] { c.IsDFS ? "DFS" : null, c.IsPSC ? "PSC" : null }.OfType<string>());
                var cells = new List<string>
                {
                    $"{rank++}", c.RangeLabel, c.Grade, $"{c.NoiseRiseDB:0.0} dB",
                    c.PeakNoiseRiseDB is { } p ? $"{p:0.0} dB" : "—", $"{c.Contenders}",
                    c.Utilization is { } u ? $"{u:P0}" : "—", flags,
                };
                _ranking.Items.Add(Row(RankingColumns, cells, bold: rank == 2));
            }
        });
        _rankingShown = rankingView;
    }

    void RenderConnection()
    {
        _connectionPanel.Children.Clear();
        if (_linkError != null)
            _connectionPanel.Children.Add(new TextBlock { Text = $"Couldn't read the connection: {_linkError}", TextWrapping = TextWrapping.Wrap });
        var c = _connection;
        if (c?.Bssid == null)
        {
            _connectionPanel.Children.Add(new TextBlock { Text = "Not connected", Opacity = 0.7 });
            return;
        }
        var heard = _lastEntries.FirstOrDefault(e => e.Bssid == c.Bssid);
        var net = _state?.Networks.FirstOrDefault(n => n.Bssid == c.Bssid);
        var rows = new (string, string)[]
        {
            ("Network", c.Ssid ?? "(hidden)"),
            ("BSSID", c.Bssid),
            ("Signal", heard != null ? $"{heard.Rssi} dBm ({c.SignalQuality}%)" : $"{c.SignalQuality}%"),
            ("Channel", net != null ? $"{net.RangeLabel} · {net.WidthMHz} MHz · {Bands.Label(net.Band)}" : "—"),
            ("Transmit rate", ViewLogic.Rate(c.TxRateKbps)),
            ("Receive rate", ViewLogic.Rate(c.RxRateKbps)),
            ("PHY mode", WlanLayout.PhyName(c.PhyType)),
            ("Security", WlanLayout.Security(c.SecurityEnabled, c.AuthAlgorithm).Label),
        };
        foreach (var (k, v) in rows)
            _connectionPanel.Children.Add(Row([(k, 110), (v, 340)], new[] { k, v }));
    }
}
