using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace IperfDash;

public partial class MainWindow : Window
{
    internal static readonly Brush Green = Frozen("#3DD68C"), Amber = Frozen("#F5A524"), Red = Frozen("#FF5C5C"),
        Blue = Frozen("#4CC2FF"), Grey = Frozen("#8B93A1"), White = Frozen("#E6E8EB");

    readonly IperfLog _log;
    readonly AppSettings _settings;
    readonly Dictionary<string, string> _opts;
    readonly CancellationTokenSource _cts = new();
    readonly BenchmarkRunner _runner = new();

    string? _iperf;
    int _seenVersion = -1;
    long _lastFrame = Stopwatch.GetTimestamp();
    long _lastProcCheck;
    bool _iperfRunning, _closeAfterStop, _installing, _syncingDuration;
    StatusKind _status = StatusKind.Idle;

    double _targetMbps, _shownMbps = double.NaN;
    double _targetBar, _shownBar;
    bool _hasData;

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
        foreach (RadioButton rb in RangePanel.Children)
        {
            if (double.Parse((string)rb.Tag) == range) rb.IsChecked = true;
            rb.Checked += (s, _) =>
            {
                Chart.WindowSec = _settings.ChartRangeSec = double.Parse((string)((RadioButton)s!).Tag);
                _settings.Save();
            };
        }
        Chart.WindowSec = range;

        // Test controls
        StreamsBox.Text = settings.Streams.ToString();
        SetDurationUi(settings.DurationSec);
        foreach (RadioButton rb in DurationPanel.Children)
            rb.Checked += (s, _) =>
            {
                if (_syncingDuration) return;
                SetDurationUi(int.Parse((string)((RadioButton)s!).Tag));
            };
        DurationBox.TextChanged += (_, _) =>
        {
            if (_syncingDuration) return;
            _syncingDuration = true;
            Durations.TryParse(DurationBox.Text, out int sec);
            foreach (RadioButton rb in DurationPanel.Children) rb.IsChecked = (string)rb.Tag == sec.ToString();
            _syncingDuration = false;
        };
        (settings.Download ? DownBtn : UpBtn).IsChecked = true;
        UpdateServerChip();

        ServerBtn.Click += (_, _) => ChooseServer();
        SettingsBtn.Click += (_, _) => OpenSettings();
        RunBtn.Click += (_, _) => ToggleRun();
        DownloadIperfBtn.Click += (_, _) => _ = DownloadIperfAsync();
        LocateIperfBtn.Click += (_, _) => LocateIperf();
        OpenBtn.Click += (_, _) => OpenLog();
        LogsBtn.Click += (_, _) => OpenLogsFolder();
        _runner.MessageChanged += _ => Dispatcher.BeginInvoke(UpdatePanel);

        KeyDown += OnKey;
        Drop += (_, e) =>
        {
            if (!_runner.IsRunning && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) _log.SetPath(files[0]);
        };

        if (opts.TryGetValue("trace", out var tracePath))
            ConsoleControl.Trace = m => File.AppendAllText(tracePath, $"{DateTime.Now:HH:mm:ss.fff} {m}{Environment.NewLine}");

        SourceInitialized += (_, _) => { UseDarkTitleBar(); FitToScreen(); };
        Loaded += (_, _) =>
        {
            RefreshIperf();
            _ = Task.Run(PollLoop);
            CompositionTarget.Rendering += OnFrame;
            if (_opts.ContainsKey("start")) ToggleRun();
            if (_opts.TryGetValue("stop-after", out var ms) && int.TryParse(ms, out int stopMs))
                _ = Task.Delay(stopMs).ContinueWith(_ => Dispatcher.Invoke(_runner.Stop));
            if (_opts.TryGetValue("snapshot", out var png)) _ = SnapshotAsync(png);
            if (_opts.TryGetValue("benchmark", out var scope)) Dispatcher.BeginInvoke(() => _ = BenchmarkAsync(scope));
            else if (_opts.TryGetValue("open", out var dialog))
                Dispatcher.BeginInvoke(dialog switch
                {
                    "settings" => OpenSettings,
                    "benchmark" => () => _ = BenchmarkAsync(null),
                    _ => ChooseServer,
                });
        };
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            CompositionTarget.Rendering -= OnFrame;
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
            NoticeText.Text = string.IsNullOrWhiteSpace(_settings.IperfPath)
                ? "iperf3 isn't installed (or not where this app can find it). Download the latest Windows build, or point to an iperf3.exe you already have."
                : $"iperf3 was not found at {_settings.IperfPath}. Download it, or locate it again.";
            NoticeButtons.Visibility = Visibility.Visible;
            Notice.Visibility = Visibility.Visible;
        }
        else Notice.Visibility = Visibility.Collapsed;
        UpdateRunButton();
    }

    async Task DownloadIperfAsync()
    {
        if (_installing) return;
        _installing = true;
        NoticeButtons.Visibility = Visibility.Collapsed;
        Notice.Visibility = Visibility.Visible;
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

    void LocateIperf()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Locate iperf3.exe",
            Filter = "iperf3.exe|iperf3.exe|Programs (*.exe)|*.exe",
        };
        if (dlg.ShowDialog(this) != true) return;
        _settings.IperfPath = dlg.FileName;
        _settings.Save();
        RefreshIperf();
    }

    // ---- running tests ----------------------------------------------------------------------

    void SetDurationUi(int seconds)
    {
        _syncingDuration = true;
        DurationBox.Text = Durations.Format(seconds);
        foreach (RadioButton rb in DurationPanel.Children) rb.IsChecked = (string)rb.Tag == seconds.ToString();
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
        if (!int.TryParse(StreamsBox.Text.Trim(), out int streams)) return "Streams must be a whole number";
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
            if (string.IsNullOrWhiteSpace(_settings.Server)) ChooseServer();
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

    void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SaveControlsQuietly();
        if (!_runner.IsRunning) return;
        if (!_opts.ContainsKey("snapshot") && !_closeAfterStop)
        {
            var answer = MessageBox.Show(this, "A speed test is still running.\n\nStop it and close the dashboard?",
                "iperf3 Dashboard", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) { e.Cancel = true; return; }
        }
        e.Cancel = true; // stop cleanly first (frees the server port), close when the runner returns
        _closeAfterStop = true;
        _runner.Stop();
    }

    void SaveControlsQuietly()
    {
        if (_runner.IsRunning) return;
        if (int.TryParse(StreamsBox.Text.Trim(), out int st) && st is >= 1 and <= 128) _settings.Streams = st;
        if (Durations.TryParse(DurationBox.Text, out int d)) _settings.DurationSec = d;
        _settings.Download = DownBtn.IsChecked == true;
        _settings.Save();
    }

    void ChooseServer()
    {
        var dlg = new ServerPickerWindow(_settings) { Owner = this };
        if (dlg.ShowDialog() != true) return;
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
        var dlg = new BenchmarkWindow(_settings, list.Servers) { Owner = this };
        if (startScope != null)
            dlg.Loaded += (_, _) => dlg.Start(startScope.Equals("extended", StringComparison.OrdinalIgnoreCase)
                ? BenchmarkScope.Extended : BenchmarkScope.Quick);
        if (dlg.ShowDialog() != true || dlg.Chosen is not { } s) return;
        _settings.Server = s.Host;
        _settings.Ports = s.Ports;
        _settings.ServerLabel = s.Label;
        _settings.Save();
        UpdateServerChip();
        UpdatePanel();
    }

    void OpenSettings()
    {
        var dlg = new SettingsWindow(_settings) { Owner = this };
        if (dlg.ShowDialog() != true) return;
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

    void OnFrame(object? sender, EventArgs e)
    {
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
        double barW = Math.Max(0, Math.Min(1, _shownBar)) * PlanTrack.ActualWidth;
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
        FooterText.ToolTip = _log.Path;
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
            PlanTrack.Visibility = s.HasPlan ? Visibility.Visible : Visibility.Collapsed;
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
            PlanTrack.Visibility = Visibility.Visible;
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
            PlanTrack.Visibility = Visibility.Collapsed;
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

    void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5) { ToggleRun(); e.Handled = true; return; }
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.O && !_runner.IsRunning) OpenLog();
            else if (e.Key == Key.OemComma && !_runner.IsRunning) OpenSettings();
            return;
        }
        if (Keyboard.FocusedElement is TextBox) return;
        int idx = e.Key switch
        {
            Key.D1 or Key.NumPad1 => 0, Key.D2 or Key.NumPad2 => 1, Key.D3 or Key.NumPad3 => 2,
            Key.D4 or Key.NumPad4 => 3, Key.D5 or Key.NumPad5 => 4, Key.D6 or Key.NumPad6 => 5,
            _ => -1,
        };
        if (idx >= 0) ((RadioButton)RangePanel.Children[idx]).IsChecked = true;
    }

    void OpenLog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open iperf3 log",
            Filter = "iperf3 logs (*.txt;*.log)|*.txt;*.log|All files (*.*)|*.*",
            InitialDirectory = Directory.Exists(_settings.EffectiveLogsFolder) ? _settings.EffectiveLogsFolder : null,
        };
        if (dlg.ShowDialog(this) == true) _log.SetPath(dlg.FileName);
    }

    void OpenLogsFolder()
    {
        Directory.CreateDirectory(_settings.EffectiveLogsFolder);
        Process.Start(new ProcessStartInfo(_settings.EffectiveLogsFolder) { UseShellExecute = true });
    }

    /// <summary>Test/doc aid: --snapshot out.png [--delay ms] renders the window to a PNG and closes.</summary>
    async Task SnapshotAsync(string png)
    {
        int delay = _opts.TryGetValue("delay", out var d) ? int.Parse(d) : 2500;
        await Task.Delay(delay);
        Window target = OwnedWindows.Count > 0 ? OwnedWindows[0] : this;
        var root = (FrameworkElement)VisualTreeHelper.GetChild(target, 0);
        double scale = VisualTreeHelper.GetDpi(target).DpiScaleX;
        var bmp = new RenderTargetBitmap((int)(root.ActualWidth * scale), (int)(root.ActualHeight * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        await using (var fs = File.Create(png)) enc.Save(fs);
        if (target == this) { Close(); return; }
        target.Closed += (_, _) => Close(); // a dialog may first stop a running test (benchmark)
        target.Close();
    }

    /// <summary>Shrinks the window to the screen's work area (minus the taskbar) and centres it there.</summary>
    void FitToScreen()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width - 16);
        Height = Math.Min(Height, area.Height - 16);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    internal static void UseDarkTitleBar(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        int on = 1;
        if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int)); // pre-20H1 attribute id
    }

    void UseDarkTitleBar() => UseDarkTitleBar(this);

    static Brush Frozen(string hex)
    {
        var b = (Brush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }
}
