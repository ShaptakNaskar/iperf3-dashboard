using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace IperfDash;

public partial class MainWindow : Window
{
    internal static readonly IBrush Green = Solid("#3DD68C"), Amber = Solid("#F5A524"), Red = Solid("#FF5C5C"),
        Blue = Solid("#4CC2FF"), Grey = Solid("#8B93A1"), White = Solid("#E6E8EB");

    readonly IperfLog _log;
    readonly AppSettings _settings;
    readonly Dictionary<string, string> _opts;
    readonly CancellationTokenSource _cts = new();
    readonly BenchmarkRunner _runner = new();

    string? _iperf;
    int _seenVersion = -1;
    long _lastFrame = Stopwatch.GetTimestamp();
    long _lastProcCheck;
    bool _iperfRunning, _closeAfterStop, _confirmingClose, _closed, _installing, _syncingDuration;
    StatusKind _status = StatusKind.Idle;

    double _targetMbps, _shownMbps = double.NaN;
    double _targetBar, _shownBar;
    bool _hasData;

    // Designer only.
    public MainWindow() : this(new IperfLog(""), new AppSettings(), new()) { }

    public MainWindow(IperfLog log, AppSettings settings, Dictionary<string, string> opts)
    {
        InitializeComponent();
        _log = log;
        _settings = settings;
        _opts = opts;
        Chart.Log = log;
        Chart.PlanMbps = settings.PlanMbps;

        // Chart range
        double range = opts.TryGetValue("range", out var r) && double.TryParse(r, out double rv) ? rv : settings.ChartRangeSec;
        foreach (var rb in RangePanel.Children.OfType<RadioButton>())
        {
            if (double.Parse((string)rb.Tag!) == range) rb.IsChecked = true;
            rb.IsCheckedChanged += (_, _) =>
            {
                if (rb.IsChecked != true) return;
                Chart.WindowSec = _settings.ChartRangeSec = double.Parse((string)rb.Tag!);
                _settings.Save();
            };
        }
        Chart.WindowSec = range;

        // Test controls
        StreamsBox.Text = settings.Streams.ToString();
        SetDurationUi(settings.DurationSec);
        foreach (var rb in DurationPanel.Children.OfType<RadioButton>())
            rb.IsCheckedChanged += (_, _) =>
            {
                if (_syncingDuration || rb.IsChecked != true) return;
                SetDurationUi(int.Parse((string)rb.Tag!));
            };
        DurationBox.TextChanged += (_, _) =>
        {
            if (_syncingDuration) return;
            _syncingDuration = true;
            Durations.TryParse(DurationBox.Text, out int sec);
            foreach (var rb in DurationPanel.Children.OfType<RadioButton>()) rb.IsChecked = (string)rb.Tag! == sec.ToString();
            _syncingDuration = false;
        };
        (settings.Download ? DownBtn : UpBtn).IsChecked = true;
        UpdateServerChip();

        ServerBtn.Click += (_, _) => _ = ChooseServerAsync();
        SettingsBtn.Click += (_, _) => _ = OpenSettingsAsync();
        RunBtn.Click += (_, _) => ToggleRun();
        DownloadIperfBtn.Click += (_, _) => _ = DownloadIperfAsync();
        LocateIperfBtn.Click += (_, _) => _ = LocateIperfAsync();
        OpenBtn.Click += (_, _) => _ = OpenLogAsync();
        LogsBtn.Click += (_, _) => _ = OpenLogsFolderAsync();
        _runner.MessageChanged += _ => Dispatcher.UIThread.Post(UpdatePanel);

        KeyDown += OnKey;
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (_runner.IsRunning) return;
            if (e.DataTransfer.TryGetFiles() is { Length: > 0 } files && files[0].TryGetLocalPath() is { } p) _log.SetPath(p);
        });

        if (opts.TryGetValue("trace", out var tracePath))
            ConsoleControl.Trace = m => File.AppendAllText(tracePath, $"{DateTime.Now:HH:mm:ss.fff} {m}{Environment.NewLine}");

        Opened += (_, _) =>
        {
            FitToScreen();
            RefreshIperf();
            _ = Task.Run(PollLoop);
            RequestAnimationFrame(OnFrame);
            if (_opts.ContainsKey("start")) ToggleRun();
            if (_opts.TryGetValue("stop-after", out var ms) && int.TryParse(ms, out int stopMs))
                _ = Task.Delay(stopMs).ContinueWith(_ => Dispatcher.UIThread.Post(_runner.Stop));
            if (_opts.TryGetValue("snapshot", out var png)) _ = SnapshotAsync(png);
            if (_opts.TryGetValue("benchmark", out var scope)) Dispatcher.UIThread.Post(() => _ = BenchmarkAsync(scope));
            else if (_opts.TryGetValue("open", out var dialog))
                Dispatcher.UIThread.Post(() => _ = dialog switch
                {
                    "settings" => OpenSettingsAsync(),
                    "benchmark" => BenchmarkAsync(null),
                    _ => ChooseServerAsync(),
                });
        };
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            _cts.Cancel();
        };
    }

    // ---- iperf3 discovery / install ---------------------------------------------------------

    void RefreshIperf()
    {
        _iperf = IperfTool.Find(_settings.IperfPath);
        if (_installing) return;
        if (_iperf == null)
        {
            NoticeText.Text = !string.IsNullOrWhiteSpace(_settings.IperfPath)
                ? $"iperf3 was not found at {_settings.IperfPath}. " + (IperfTool.CanInstall ? "Download it, or locate it again." : "Install it, or locate it again.")
                : IperfTool.CanInstall
                    ? "iperf3 isn't installed (or not where this app can find it). Download the latest Windows build, or point to an iperf3.exe you already have."
                    : $"iperf3 isn't installed (or not on your PATH): {IperfTool.InstallHint}. Or point to an iperf3 you already have.";
            DownloadIperfBtn.IsVisible = IperfTool.CanInstall;
            NoticeButtons.IsVisible = true;
            Notice.IsVisible = true;
        }
        else Notice.IsVisible = false;
        UpdateRunButton();
    }

    async Task DownloadIperfAsync()
    {
        if (_installing || !IperfTool.CanInstall) return;
        _installing = true;
        NoticeButtons.IsVisible = false;
        Notice.IsVisible = true;
        var progress = new Progress<string>(m => NoticeText.Text = m);
        try
        {
            var exe = await IperfTool.InstallLatestAsync(_settings.IperfReleaseRepo, _settings.IperfAssetPattern, progress, _cts.Token);
            _settings.IperfPath = exe;
            _settings.Save();
            _installing = false;
            RefreshIperf();
        }
        catch (Exception ex)
        {
            _installing = false;
            RefreshIperf();
            NoticeText.Text = $"Download failed: {ex.Message}";
        }
    }

    async Task LocateIperfAsync()
    {
        if (await PickIperfAsync(this) is not { } path) return;
        _settings.IperfPath = path;
        _settings.Save();
        RefreshIperf();
    }

    /// <summary>File picker for the iperf3 program; returns its path or null.</summary>
    internal static async Task<string?> PickIperfAsync(TopLevel owner)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Locate {IperfTool.ExeName}",
            AllowMultiple = false,
            FileTypeFilter = OperatingSystem.IsWindows()
                ? [new FilePickerFileType("iperf3.exe") { Patterns = ["iperf3.exe"] }, new FilePickerFileType("Programs") { Patterns = ["*.exe"] }]
                : null,
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    // ---- running tests ----------------------------------------------------------------------

    void SetDurationUi(int seconds)
    {
        _syncingDuration = true;
        DurationBox.Text = Durations.Format(seconds);
        foreach (var rb in DurationPanel.Children.OfType<RadioButton>()) rb.IsChecked = (string)rb.Tag! == seconds.ToString();
        _syncingDuration = false;
    }

    void UpdateServerChip()
    {
        if (string.IsNullOrWhiteSpace(_settings.Server))
        {
            ServerTitle.Text = "Choose a server…";
            ServerSub.Text = "public list or your own";
        }
        else
        {
            ServerTitle.Text = $"{_settings.Server}  :{_settings.Ports}";
            ServerSub.Text = _settings.ServerLabel.Length > 0 ? _settings.ServerLabel : "custom server";
        }
    }

    void UpdateRunButton()
    {
        bool running = _runner.IsRunning;
        RunBtn.Content = running ? "■   Stop test" : "▶   Start test";
        RunBtn.Background = running ? Red : Blue;
        RunBtn.IsEnabled = running || _iperf != null;
        TestPanel.IsEnabled = !running;
        OpenBtn.IsEnabled = !running;
        SettingsBtn.IsEnabled = !running;
    }

    void ToggleRun()
    {
        if (_runner.IsRunning) _runner.Stop();
        else _ = StartTestAsync();
    }

    /// <summary>Copies the control bar into the settings; returns an error message or null.</summary>
    string? ReadTestControls()
    {
        if (!int.TryParse((StreamsBox.Text ?? "").Trim(), out int streams)) return "Streams must be a whole number";
        if (!Durations.TryParse(DurationBox.Text, out int dur)) return "Duration must look like 90, 45s, 5m, 1h30m or 24h (max 24h)";
        _settings.Streams = streams;
        _settings.DurationSec = dur;
        _settings.Download = DownBtn.IsChecked == true;
        return _settings.ValidateTest();
    }

    async Task StartTestAsync()
    {
        if (_runner.IsRunning) return;
        RefreshIperf();
        if (_iperf == null) return;
        if (ReadTestControls() is { } problem)
        {
            _runnerHint = problem;
            UpdatePanel();
            if (string.IsNullOrWhiteSpace(_settings.Server)) await ChooseServerAsync();
            return;
        }
        _runnerHint = "";
        _settings.Save();

        string logPath = BenchmarkRunner.NewLogPath(_settings);
        _log.SetPath(logPath);
        var task = _runner.RunAsync(_iperf, _settings, logPath, _log);
        UpdateRunButton();
        try { await task; }
        finally
        {
            UpdateRunButton();
            UpdatePanel();
            if (_closeAfterStop) Close();
        }
    }

    string _runnerHint = "";

    void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        SaveControlsQuietly();
        if (!_runner.IsRunning) return;
        e.Cancel = true; // stop cleanly first (frees the server port), close when the runner returns
        if (_closeAfterStop || _confirmingClose) return;
        if (_opts.ContainsKey("snapshot")) { _closeAfterStop = true; _runner.Stop(); return; }
        _ = ConfirmCloseAsync();
    }

    async Task ConfirmCloseAsync()
    {
        _confirmingClose = true;
        try
        {
            bool ok = await ConfirmDialog.ShowAsync(this, "iperf3 Dashboard",
                "A speed test is still running.\n\nStop it and close the dashboard?", "Stop and close");
            if (!ok) return;
            _closeAfterStop = true;
            if (_runner.IsRunning) _runner.Stop();
            else Close();
        }
        finally { _confirmingClose = false; }
    }

    void SaveControlsQuietly()
    {
        if (_runner.IsRunning) return;
        if (int.TryParse((StreamsBox.Text ?? "").Trim(), out int st) && st is >= 1 and <= 128) _settings.Streams = st;
        if (Durations.TryParse(DurationBox.Text, out int d)) _settings.DurationSec = d;
        _settings.Download = DownBtn.IsChecked == true;
        _settings.Save();
    }

    async Task ChooseServerAsync()
    {
        var dlg = new ServerPickerWindow(_settings);
        if (!await dlg.ShowDialog<bool>(this)) return;
        _settings.Server = dlg.ChosenHost;
        _settings.Ports = dlg.ChosenPorts;
        _settings.ServerLabel = dlg.ChosenLabel;
        if (dlg.ChosenNoReverse && DownBtn.IsChecked == true)
            _runnerHint = "Note: this server's listing doesn't mention download (-R) support";
        else _runnerHint = "";
        _settings.Save();
        UpdateServerChip();
        UpdatePanel();
    }

    /// <summary>
    /// Test aid (--open benchmark, --benchmark quick|extended): the benchmark window straight from the main window,
    /// optionally starting at once. Users get to it from the server picker.
    /// </summary>
    async Task BenchmarkAsync(string? startScope)
    {
        var list = await ServerList.LoadAsync(_settings.ServerListUrl, refresh: false, _cts.Token);
        var dlg = new BenchmarkWindow(_settings, list.Servers);
        if (startScope != null)
            dlg.Opened += (_, _) => dlg.Start(startScope.Equals("extended", StringComparison.OrdinalIgnoreCase)
                ? BenchmarkScope.Extended : BenchmarkScope.Quick);
        if (!await dlg.ShowDialog<bool>(this) || dlg.Chosen is not { } s) return;
        _settings.Server = s.Host;
        _settings.Ports = s.Ports;
        _settings.ServerLabel = s.Label;
        _settings.Save();
        UpdateServerChip();
        UpdatePanel();
    }

    async Task OpenSettingsAsync()
    {
        var dlg = new SettingsWindow(_settings);
        if (!await dlg.ShowDialog<bool>(this)) return;
        _settings.Save();
        Chart.PlanMbps = _settings.PlanMbps;
        RefreshIperf();
        UpdatePanel();
    }

    // ---- frame loop / panel -------------------------------------------------------------------

    async Task PollLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { _log.Poll(); }
            catch (Exception) { /* file briefly locked or replaced: try again next tick */ }
            try { await Task.Delay(100, _cts.Token); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>Runs once per display frame while the window is open.</summary>
    void OnFrame(TimeSpan _)
    {
        if (_closed) return;
        RequestAnimationFrame(OnFrame);

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Min(0.1, (now - _lastFrame) / (double)Stopwatch.Frequency);
        _lastFrame = now;

        bool statusTick = false;
        if (Stopwatch.GetElapsedTime(_lastProcCheck).TotalSeconds >= 1)
        {
            _lastProcCheck = now;
            _iperfRunning = _runner.IsRunning || IperfLog.IsIperfRunning();
            statusTick = true;
        }

        int version;
        lock (_log.Sync) version = _log.Version;
        if (version != _seenVersion || statusTick)
        {
            _seenVersion = version;
            UpdatePanel();
        }

        double k = 1 - Math.Exp(-dt / 0.16);
        if (_hasData)
        {
            _shownMbps = double.IsNaN(_shownMbps) ? _targetMbps : _shownMbps + (_targetMbps - _shownMbps) * k;
            SetText(CurMbps, IperfLog.Mbps(_shownMbps));
            SetText(CurMBs, (_shownMbps / 8).ToString("0.0"));
        }
        _shownBar += (_targetBar - _shownBar) * k;
        double barW = Math.Max(0, Math.Min(1, _shownBar)) * PlanTrack.Bounds.Width;
        if (Math.Abs(PlanBar.Width - barW) > 0.25) PlanBar.Width = barW;

        StatusDot.Opacity = _status == StatusKind.Live
            ? 0.55 + 0.45 * Math.Cos(now / (double)Stopwatch.Frequency * Math.PI * 1.25)
            : 1;

        Chart.OnFrame(dt);
    }

    void UpdatePanel()
    {
        string server, footer;
        (StatusKind Kind, string Text) status;
        double last, mean, l60, min, minT, max, maxT, bytes, gbh, lastT, final;
        int count, low = 0, dips = 0;
        bool reverse;
        DateTime? start;
        var s = _settings;
        lock (_log.Sync)
        {
            var l = _log;
            status = l.Describe(_iperfRunning);
            count = l.Count;
            last = l.LastMbps; mean = l.Mean; l60 = l.MeanLast(60);
            min = l.Min; minT = l.MinT; max = l.Max; maxT = l.MaxT;
            bytes = l.TotalBytes; gbh = l.GbPerHour; lastT = l.LastT; final = l.FinalMbps;
            start = l.StartClock; reverse = l.Reverse;
            if (s.HasPlan) { low = l.CountBelow(s.LowMbps); dips = l.CountBelow(s.DipMbps); }
            server = l.Host.Length > 0
                ? $"{l.Host}:{l.Port}   ·   {Math.Max(1, l.Streams)} stream{(l.Streams == 1 ? "" : "s")}   ·   {(l.Reverse ? "download" : "upload")}"
                : "";
            string note = _runner.IsRunning || _runner.Message.Length > 0 ? _runner.Message : "";
            if (_runnerHint.Length > 0) note = _runnerHint;
            footer = (note.Length > 0 ? note + "   ·   " : "")
                     + (l.Path.Length > 0 ? $"{Path.GetFileName(l.Path)}   ·   {count:N0} samples" : "No runs yet – choose a server and press Start")
                     + (l.Loading ? "   ·   loading…" : "")
                     + (l.LastError.Length > 0 && !_runner.IsRunning ? $"   ·   {l.LastError}" : "");
        }

        _status = status.Kind;
        StatusText.Text = status.Text;
        var statusBrush = status.Kind switch
        {
            StatusKind.Live => Green,
            StatusKind.Warming or StatusKind.Stalled or StatusKind.Stopped => Amber,
            StatusKind.Ended or StatusKind.Error => Red,
            StatusKind.Finished => Blue,
            _ => Grey,
        };
        StatusDot.Fill = statusBrush;
        StatusText.Foreground = statusBrush;
        ServerText.Text = server;
        FooterText.Text = footer;
        ToolTip.SetTip(FooterText, _log.Path.Length > 0 ? _log.Path : null);
        HeroCaption.Text = status.Kind is StatusKind.Live or StatusKind.Warming or StatusKind.Stalled
            ? "CURRENT SPEED" : "LAST SECOND";
        DataCaption.Text = reverse || count == 0 ? "DOWNLOADED" : "UPLOADED";
        LowCaption.Text = $"BELOW {s.LowPercent:0.#}% OF PLAN";
        DipCaption.Text = $"DIPS BELOW {s.DipPercent:0.#}%";

        _hasData = count > 0;
        if (!_hasData)
        {
            _shownMbps = double.NaN;
            _targetBar = 0;
            CurMbps.Text = CurMBs.Text = "--";
            CurMbps.Foreground = White;
            PlanText.Text = s.HasPlan ? $"Plan: {s.PlanMbps:N0} Mbps" : "Set your plan speed in Settings to compare against it";
            PlanTrack.IsVisible = s.HasPlan;
            foreach (var tb in new[] { AvgVal, L60Val, MinVal, MaxVal, DataVal, TimeVal, LowVal, DipVal }) tb.Text = "--";
            foreach (var tb in new[] { AvgSub, L60Sub, MinSub, MaxSub, DataSub, TimeSub, LowSub, DipSub }) tb.Text = "";
            return;
        }

        _targetMbps = last;
        if (s.HasPlan)
        {
            double pct = last / s.PlanMbps;
            _targetBar = pct;
            var tone = last >= s.LowMbps ? Green : last >= s.DipMbps ? Amber : Red;
            CurMbps.Foreground = tone;
            PlanBar.Background = tone;
            PlanTrack.IsVisible = true;
            PlanText.Text = $"{pct:P0} of your {s.PlanMbps:N0} Mbps plan";
            LowVal.Text = $"{(double)low / count:P1}";
            LowSub.Text = $"{low:N0} s under {s.LowMbps:N0} Mbps";
            DipVal.Text = $"{dips:N0}";
            DipSub.Text = $"seconds under {s.DipMbps:N0} Mbps";
        }
        else
        {
            _targetBar = 0;
            CurMbps.Foreground = Blue;
            PlanTrack.IsVisible = false;
            PlanText.Text = "Set your plan speed in Settings to compare against it";
            LowVal.Text = DipVal.Text = "--";
            LowSub.Text = DipSub.Text = "set your plan in Settings";
        }

        AvgVal.Text = $"{IperfLog.Mbps(mean)} Mbps";
        AvgSub.Text = final >= 0 ? $"{mean / 8:0.0} MB/s  ·  iperf final {IperfLog.Mbps(final)}" : $"{mean / 8:0.0} MB/s";
        L60Val.Text = $"{IperfLog.Mbps(l60)} Mbps";
        L60Sub.Text = $"{l60 / 8:0.0} MB/s";
        MinVal.Text = $"{IperfLog.Mbps(min)} Mbps";
        MinSub.Text = $"{min / 8:0.0} MB/s  ·  at {At(minT, start)}";
        MaxVal.Text = $"{IperfLog.Mbps(max)} Mbps";
        MaxSub.Text = $"{max / 8:0.0} MB/s  ·  at {At(maxT, start)}";
        DataVal.Text = bytes >= 1e9 ? $"{bytes / 1e9:0.00} GB" : $"{bytes / 1e6:0} MB";
        DataSub.Text = lastT > 0 ? $"≈ {gbh:N0} GB per hour" : "";
        TimeVal.Text = IperfLog.Elapsed(lastT);
        TimeSub.Text = start is { } st ? $"started {st:HH:mm:ss}" : "";
    }

    static string At(double t, DateTime? start) =>
        start is { } s ? $"{s.AddSeconds(t):HH:mm:ss}" : $"+{IperfLog.Elapsed(t)}";

    static void SetText(TextBlock tb, string text)
    {
        if (tb.Text != text) tb.Text = text;
    }

    // ---- misc UI ----------------------------------------------------------------------------

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5) { ToggleRun(); e.Handled = true; return; }
        if (e.KeyModifiers == KeyModifiers.Control)
        {
            if (e.Key == Key.O && !_runner.IsRunning) _ = OpenLogAsync();
            else if (e.Key == Key.OemComma && !_runner.IsRunning) _ = OpenSettingsAsync();
            return;
        }
        if (FocusManager?.GetFocusedElement() is TextBox) return;
        int idx = e.Key switch
        {
            Key.D1 or Key.NumPad1 => 0, Key.D2 or Key.NumPad2 => 1, Key.D3 or Key.NumPad3 => 2,
            Key.D4 or Key.NumPad4 => 3, Key.D5 or Key.NumPad5 => 4, Key.D6 or Key.NumPad6 => 5,
            _ => -1,
        };
        if (idx >= 0) ((RadioButton)RangePanel.Children[idx]).IsChecked = true;
    }

    async Task OpenLogAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open iperf3 log",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("iperf3 logs (*.txt, *.log)") { Patterns = ["*.txt", "*.log"] },
                new FilePickerFileType("All files") { Patterns = ["*"] },
            ],
            SuggestedStartLocation = Directory.Exists(_settings.EffectiveLogsFolder)
                ? await StorageProvider.TryGetFolderFromPathAsync(_settings.EffectiveLogsFolder)
                : null,
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) _log.SetPath(path);
    }

    async Task OpenLogsFolderAsync()
    {
        Directory.CreateDirectory(_settings.EffectiveLogsFolder);
        await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(_settings.EffectiveLogsFolder));
    }

    /// <summary>Test/doc aid: --snapshot out.png [--delay ms] renders the window to a PNG and closes.</summary>
    async Task SnapshotAsync(string png)
    {
        int delay = _opts.TryGetValue("delay", out var d) ? int.Parse(d) : 2500;
        await Task.Delay(delay);
        Window target = OwnedWindows.Count > 0 ? OwnedWindows[0] : this;
        double scale = target.RenderScaling;
        var size = new PixelSize((int)(target.Bounds.Width * scale), (int)(target.Bounds.Height * scale));
        using (var bmp = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale)))
        {
            bmp.Render(target);
            bmp.Save(png, PngBitmapEncoderOptions.Default);
        }
        if (target == this) { Close(); return; }
        target.Closed += (_, _) => Close(); // a dialog may first stop a running test (benchmark)
        target.Close();
    }

    /// <summary>Shrinks the window to the screen's work area (minus the taskbar) and centres it there.</summary>
    void FitToScreen()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen) return;
        double scale = screen.Scaling;
        var area = screen.WorkingArea;
        double areaW = area.Width / scale, areaH = area.Height / scale;
        if (Width <= areaW - 16 && Height <= areaH - 16) return;
        Width = Math.Min(Width, areaW - 16);
        Height = Math.Min(Height, areaH - 16);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);
        Position = new PixelPoint(area.X + (int)((area.Width - Width * scale) / 2), area.Y + (int)((area.Height - Height * scale) / 2));
    }

    static IBrush Solid(string hex) => new ImmutableSolidColorBrush(Color.Parse(hex));
}
