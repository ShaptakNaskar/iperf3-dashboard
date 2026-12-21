using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace IperfDash;

/// <summary>The terminal app: dashboard, test runner, server picker and simple prompts.</summary>
sealed class TuiApp
{
    static readonly (string Key, string Label, double Sec)[] Ranges =
        { ("1", "1m", 60), ("2", "5m", 300), ("3", "15m", 900), ("4", "1h", 3600), ("5", "6h", 21600), ("6", "All", 0) };

    static readonly Dictionary<char, string[]> Big = new()
    {
        ['0'] = new[] { "█▀█", "█ █", "▀▀▀" }, ['1'] = new[] { "▀█ ", " █ ", "▀▀▀" },
        ['2'] = new[] { "▀▀█", "█▀▀", "▀▀▀" }, ['3'] = new[] { "▀▀█", " ▀█", "▀▀▀" },
        ['4'] = new[] { "█ █", "▀▀█", "  ▀" }, ['5'] = new[] { "█▀▀", "▀▀█", "▀▀▀" },
        ['6'] = new[] { "█▀▀", "█▀█", "▀▀▀" }, ['7'] = new[] { "▀▀█", "  █", "  ▀" },
        ['8'] = new[] { "█▀█", "█▀█", "▀▀▀" }, ['9'] = new[] { "█▀█", "▀▀█", "▀▀▀" },
        ['.'] = new[] { " ", " ", "▀" }, [','] = new[] { " ", " ", "▄" }, ['-'] = new[] { "   ", "▀▀▀", "   " },
    };

    readonly IperfLog _log;
    readonly AppSettings _s;
    readonly Dictionary<string, string> _opts;
    readonly BenchmarkRunner _runner = new();
    readonly CancellationTokenSource _cts = new();

    Task? _runTask;
    string? _iperf;
    bool _quit, _installing;
    volatile bool _iperfProc;
    long _lastKeyAt;
    string _note = "";
    int _noteColor = Pal.Muted;
    long _noteAt;
    int _range;
    double _shown = double.NaN;
    long _lastTick = Stopwatch.GetTimestamp();
    Prompt? _prompt;
    Picker? _picker;

    public TuiApp(IperfLog log, AppSettings settings, Dictionary<string, string> opts)
    {
        _log = log;
        _s = settings;
        _opts = opts;
        _range = Math.Max(0, Array.FindIndex(Ranges, r => r.Sec == settings.ChartRangeSec));
        if (Array.FindIndex(Ranges, r => r.Sec == settings.ChartRangeSec) < 0) _range = 1;
        _iperf = IperfTool.Find(_s.IperfPath);
    }

    // ---- main loop ----------------------------------------------------------------------------

    /// <summary>Frame pacing: smooth while something moves, gentle on the CPU otherwise.</summary>
    static readonly TimeSpan FastFrame = TimeSpan.FromSeconds(1 / 60.0), IdleFrame = TimeSpan.FromSeconds(1 / 15.0);

    public int Run()
    {
        var poller = Task.Run(async () =>
        {
            long lastProc = 0;
            while (!_cts.IsCancellationRequested)
            {
                try { _log.Poll(); } catch { /* retry next tick */ }
                // Scanning the process list takes several ms on Linux: keep it off the render thread.
                if (Stopwatch.GetElapsedTime(lastProc).TotalSeconds >= 1)
                {
                    lastProc = Stopwatch.GetTimestamp();
                    _iperfProc = _runner.IsRunning || IperfLog.IsIperfRunning();
                }
                try { await Task.Delay(100, _cts.Token); } catch (OperationCanceledException) { }
            }
        });
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; RequestQuit(); };
        if (_opts.ContainsKey("start")) StartOrStop();
        if (_opts.TryGetValue("benchmark", out var bs)) Benchmark(bs);
        // Test aids: stop the test / quit after a delay.
        if (_opts.TryGetValue("stop-after", out var sa) && int.TryParse(sa, out int saMs))
            _ = Task.Delay(saMs).ContinueWith(_ => _runner.Stop());
        if (_opts.TryGetValue("exit-after", out var ea) && int.TryParse(ea, out int eaMs))
            _ = Task.Delay(eaMs).ContinueWith(_ => RequestQuit());

        using var term = new Terminal();
        var stats = new FrameStats();
        Grid? prev = null;
        while (true)
        {
            var frameStart = Stopwatch.GetTimestamp();
            while (term.KeyAvailable) { OnKey(Console.ReadKey(true)); _lastKeyAt = Stopwatch.GetTimestamp(); }
            if (_quit && _runTask is null or { IsCompleted: true } && _picker?.Busy != true) break;

            var (w, h) = term.Size();
            if (prev != null && (prev.W != w || prev.H != h)) { term.Clear(); prev = null; }
            var grid = Render(w, h);
            term.WriteFrame(grid.Diff(prev));
            prev = grid;

            bool moving;
            lock (_log.Sync) moving = _log.IsStreaming;
            moving |= _runner.IsRunning || Stopwatch.GetElapsedTime(_lastKeyAt).TotalSeconds < 1;
            var left = (moving ? FastFrame : IdleFrame) - Stopwatch.GetElapsedTime(frameStart);
            if (left > TimeSpan.Zero) Thread.Sleep(left);
            stats.Frame(frameStart, moving);
        }
        _cts.Cancel();
        try { poller.Wait(1000); } catch { }
        _s.Save();
        return 0;
    }

    void RequestQuit()
    {
        _quit = true;
        if (_runner.IsRunning) { _runner.Stop(); Note("Stopping the test before quitting…", Pal.Amber); }
        if (_picker?.Busy == true) _picker.StopBenchmark();
    }

    void Note(string text, int color = Pal.Muted)
    {
        _note = text;
        _noteColor = color;
        _noteAt = Stopwatch.GetTimestamp();
    }

    // ---- actions ------------------------------------------------------------------------------

    void StartOrStop()
    {
        if (_runner.IsRunning) { _runner.Stop(); return; }
        _iperf = IperfTool.Find(_s.IperfPath);
        if (_iperf == null)
        {
            Note(IperfTool.CanInstall
                ? "iperf3 not found – press i to download it, or start with --iperf PATH"
                : $"iperf3 not found – {IperfTool.InstallHint}, or start with --iperf PATH", Pal.Amber);
            return;
        }
        if (_s.ValidateTest() is { } problem)
        {
            Note(problem, Pal.Amber);
            if (string.IsNullOrWhiteSpace(_s.Server)) OpenPicker();
            return;
        }
        _s.Save();
        Note("");
        string logPath = BenchmarkRunner.NewLogPath(_s);
        _log.SetPath(logPath);
        _runTask = Task.Run(() => _runner.RunAsync(_iperf, _s, logPath, _log));
    }

    void Install()
    {
        if (_installing) return;
        if (!IperfTool.CanInstall)
        {
            Note(_iperf != null ? $"Using {_iperf}" : $"iperf3 not found – {IperfTool.InstallHint}", _iperf != null ? Pal.Muted : Pal.Amber);
            return;
        }
        _installing = true;
        var progress = new Progress<string>(m => Note(m, Pal.Muted));
        _ = Task.Run(async () =>
        {
            try
            {
                var exe = await IperfTool.InstallLatestAsync(_s.IperfReleaseRepo, _s.IperfAssetPattern, progress, _cts.Token);
                _s.IperfPath = exe;
                _s.Save();
                _iperf = exe;
                Note($"iperf3 installed: {exe}", Pal.Green);
            }
            catch (Exception ex) { Note($"Download failed: {ex.Message}", Pal.Red); }
            finally { _installing = false; }
        });
    }

    void OpenPicker()
    {
        _picker = new Picker(_s, chosen =>
        {
            _picker = null;
            if (chosen == null) return;
            _s.Server = chosen.Value.Host;
            _s.Ports = chosen.Value.Ports;
            _s.ServerLabel = chosen.Value.Label;
            _s.Save();
            Note($"Server set to {_s.Server}:{_s.Ports}", Pal.Green);
        });
    }

    /// <summary>
    /// Opens the server picker's benchmark and starts it (--benchmark quick|extended). Users get there with p, then F3.
    /// </summary>
    public Task Benchmark(string scope)
    {
        if (_picker == null) OpenPicker();
        var picker = _picker!;
        var sc = scope.Equals("extended", StringComparison.OrdinalIgnoreCase) ? BenchmarkScope.Extended : BenchmarkScope.Quick;
        return picker.Loaded.ContinueWith(_ => picker.Benchmark(sc));
    }

    /// <summary>Stops a running benchmark and waits for iperf3 to exit (used by --once).</summary>
    public void StopBenchmark()
    {
        if (_picker is not { Busy: true } p) return;
        p.StopBenchmark();
        for (int i = 0; i < 100 && p.Busy; i++) Thread.Sleep(100);
    }

    void Ask(string label, string initial, Func<string, string?> submit) => _prompt = new Prompt(label, initial, submit, () => _prompt = null);

    void OnKey(ConsoleKeyInfo k)
    {
        if (_prompt != null) { _prompt.OnKey(k); return; }
        if (_picker != null) { _picker.OnKey(k); return; }

        bool idle = !_runner.IsRunning;
        char c = char.ToLowerInvariant(k.KeyChar);
        if (k.Key is ConsoleKey.Escape || c == 'q') { RequestQuit(); return; }
        if (k.Key == ConsoleKey.Enter || c == 's') { StartOrStop(); return; }
        if (c is >= '1' and <= '6')
        {
            _range = c - '1';
            _s.ChartRangeSec = Ranges[_range].Sec;
            return;
        }
        if (c == 'i') { Install(); return; }
        if (!idle)
        {
            if (c is 'p' or 't' or 'n' or 'd' or 'l') Note("Stop the test first to change settings", Pal.Amber);
            return;
        }
        switch (c)
        {
            case 'p': OpenPicker(); break;
            case 'd':
                _s.Download = !_s.Download;
                _s.Save();
                break;
            case 't':
                Ask("Duration (90, 45s, 5m, 1h30m, 24h)", Durations.Format(_s.DurationSec), v =>
                {
                    if (!Durations.TryParse(v, out int sec)) return "Use e.g. 90, 45s, 5m, 1h30m or 24h (max 24h)";
                    _s.DurationSec = sec; _s.Save(); return null;
                });
                break;
            case 'n':
                Ask("Parallel streams (1-128)", _s.Streams.ToString(), v =>
                {
                    if (!int.TryParse(v, out int n) || n is < 1 or > 128) return "Enter a number from 1 to 128";
                    _s.Streams = n; _s.Save(); return null;
                });
                break;
            case 'l':
                Ask("Plan speed in Mbps (0 = none)", _s.PlanMbps > 0 ? _s.PlanMbps.ToString(CultureInfo.InvariantCulture) : "", v =>
                {
                    if (v.Trim().Length == 0) { _s.PlanMbps = 0; _s.Save(); return null; }
                    if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double p) || p < 0) return "Enter a number of Mbps";
                    _s.PlanMbps = p; _s.Save(); return null;
                });
                break;
        }
    }

    // ---- rendering ----------------------------------------------------------------------------

    public Grid Render(int W, int H)
    {
        var g = new Grid(W, H);
        double dt = Math.Min(0.2, Stopwatch.GetElapsedTime(_lastTick).TotalSeconds);
        _lastTick = Stopwatch.GetTimestamp();
        if (W < 72 || H < 22)
        {
            g.Put(1, 0, $"Terminal too small ({W}x{H}). Need at least 72x22.", Pal.Amber);
            return g;
        }

        double plan = _s.PlanMbps;
        lock (_log.Sync)
        {
            var l = _log;
            var (kind, statusText) = l.Describe(_iperfProc);
            int count = l.Count;

            // ---- row 0: title, current log's server, status ----
            g.Put(1, 0, " iperf3 dashboard ", Pal.Text, Pal.TabBg, bold: true);
            if (l.Host.Length > 0)
                g.Put(21, 0, $"{l.Host}:{l.Port}  ·  {Math.Max(1, l.Streams)} streams  ·  {(l.Reverse ? "download" : "upload")}", Pal.Muted);
            int sc = kind switch
            {
                StatusKind.Live => Pal.Green,
                StatusKind.Warming or StatusKind.Stalled or StatusKind.Stopped => Pal.Amber,
                StatusKind.Ended or StatusKind.Error => Pal.Red,
                StatusKind.Finished => Pal.Blue,
                _ => Pal.Muted,
            };
            bool blink = kind == StatusKind.Live && Environment.TickCount64 / 600 % 2 == 1;
            g.Put(W - 2 - statusText.Length - 2, 0, "●", blink ? Pal.Dim : sc);
            g.Put(W - 2 - statusText.Length, 0, statusText, sc, bold: true);

            // ---- row 1: test setup / runner state ----
            DrawSetupLine(g, W);

            // ---- hero ----
            double cur = l.LastMbps;
            if (count > 0) _shown = double.IsNaN(_shown) ? cur : _shown + (cur - _shown) * (1 - Math.Exp(-dt / 0.16));
            else _shown = double.NaN;
            int tone = plan <= 0 || count == 0 ? Pal.Accent : cur >= _s.LowMbps ? Pal.Green : cur >= _s.DipMbps ? Pal.Amber : Pal.Red;
            string num = count > 0 ? IperfLog.Mbps(_shown) : "-";
            int x = 2;
            foreach (char ch in num)
            {
                if (!Big.TryGetValue(ch, out var glyph)) continue;
                for (int r = 0; r < 3; r++) g.Put(x, 3 + r, glyph[r], count > 0 ? tone : Pal.Dim);
                x += glyph[0].Length + 1;
            }
            g.Put(x + 1, 5, "Mbps", Pal.Muted);
            int rx = Math.Max(x + 9, 24);
            if (count > 0)
            {
                string mbs = $"{_shown / 8:0.0}";
                g.Put(rx, 3, mbs, Pal.Text, bold: true);
                g.Put(rx + mbs.Length + 1, 3, "MB/s", Pal.Muted);
                if (plan > 0)
                {
                    int barW = Math.Min(36, W - rx - 4);
                    int filled = (int)Math.Round(Math.Clamp(_shown / plan, 0, 1) * barW);
                    for (int i = 0; i < barW; i++) g.Set(rx + i, 4, '━', i < filled ? tone : Pal.Track);
                    g.Put(rx, 5, $"{cur / plan:P0} of {plan:N0} Mbps plan", Pal.Muted);
                }
                else g.Put(rx, 5, "press l to set your plan speed", Pal.Dim);
            }
            else g.Put(rx, 4, l.Loading ? "loading…" : string.IsNullOrEmpty(l.Path) ? "no runs yet – press s to start" : "waiting for data…", Pal.Muted);

            // ---- stats (rows 7-10) ----
            int colW = (W - 4) / 4;
            void Stat(int col, int row, string label, string value, string sub)
            {
                int cx = 2 + col * colW;
                g.Put(cx, row, label, Pal.Dim, bold: true);
                g.Put(cx, row + 1, value, Pal.Text, bold: true);
                if (sub.Length > 0) g.Put(cx + value.Length + 2, row + 1, sub, Pal.Muted);
            }
            DateTime? start = l.StartClock;
            string at(double t) => start is { } s0 ? s0.AddSeconds(t).ToString("HH:mm:ss") : "+" + IperfLog.Elapsed(t);
            if (count > 0)
            {
                Stat(0, 7, "AVERAGE", $"{IperfLog.Mbps(l.Mean)} Mbps", $"{l.Mean / 8:0.0} MB/s");
                Stat(1, 7, "LAST 60 S", $"{IperfLog.Mbps(l.MeanLast(60))} Mbps", $"{l.MeanLast(60) / 8:0.0} MB/s");
                Stat(2, 7, "LOWEST", $"{IperfLog.Mbps(l.Min)} Mbps", at(l.MinT));
                Stat(3, 7, "HIGHEST", $"{IperfLog.Mbps(l.Max)} Mbps", at(l.MaxT));
                double gb = l.TotalBytes / 1e9;
                Stat(0, 9, l.Reverse ? "DOWNLOADED" : "UPLOADED", gb >= 1 ? $"{gb:0.00} GB" : $"{l.TotalBytes / 1e6:0} MB",
                    l.LastT > 0 ? $"~{l.GbPerHour:N0} GB/h" : "");
                Stat(1, 9, "ELAPSED", IperfLog.Elapsed(l.LastT), start is { } s1 ? $"from {s1:HH:mm:ss}" : "");
                if (plan > 0)
                {
                    int low = l.CountBelow(_s.LowMbps), dips = l.CountBelow(_s.DipMbps);
                    Stat(2, 9, $"BELOW {_s.LowPercent:0.#}% PLAN", $"{(double)low / count:P1}", $"{low:N0} s");
                    Stat(3, 9, $"DIPS BELOW {_s.DipPercent:0.#}%", $"{dips:N0} s", $"< {_s.DipMbps:N0} Mbps");
                }
                else
                {
                    Stat(2, 9, "BELOW PLAN", "--", "press l");
                    Stat(3, 9, "DIPS", "--", "press l");
                }
            }

            // ---- range tabs (row 12) ----
            int tx = 2;
            for (int i = 0; i < Ranges.Length; i++)
            {
                string t = $" {Ranges[i].Key} {Ranges[i].Label} ";
                bool sel = i == _range;
                g.Put(tx, 12, t, sel ? Pal.Head : Pal.Muted, sel ? Pal.TabBg : -1, sel);
                tx += t.Length + 1;
            }
            const string legend = "Mbps left · MB/s right";
            g.Put(W - 2 - legend.Length, 12, legend, Pal.Dim);

            // ---- chart ----
            int top = 13, rows = H - top - 3;
            const int labL = 7, labR = 7;
            int cols = W - 1 - labL - labR;
            if (rows >= 4 && cols >= 20) ChartRenderer.Draw(g, l, top, rows, labL, cols, plan, count, Ranges[_range].Sec);
        }

        _picker?.Render(g, 2, 2, W - 4, H - 4);

        // ---- footer ----
        if (_prompt != null) _prompt.Render(g, H - 1, W);
        else if (_picker == null)
        {
            string keys = _runner.IsRunning
                ? "s stop   1-6 range   q quit"
                : "s start   p server   t duration   n streams   d down/up   l plan   1-6 range   q quit";
            g.Put(2, H - 1, keys, Pal.Muted);
        }
        return g;
    }

    void DrawSetupLine(Grid g, int W)
    {
        string setup;
        int color = Pal.Muted;
        if (_iperf == null && !_installing)
        {
            setup = IperfTool.CanInstall
                ? "iperf3 not found – press i to download the latest Windows build, or run with --iperf PATH"
                : $"iperf3 not found – {IperfTool.InstallHint}, or run with --iperf PATH";
            color = Pal.Amber;
        }
        else if (string.IsNullOrWhiteSpace(_s.Server))
        {
            setup = "No server chosen – press p to pick one from the public list (or type your own)";
            color = Pal.Amber;
        }
        else
        {
            string label = _s.ServerLabel.Length > 0 ? $" ({_s.ServerLabel})" : "";
            setup = $"▸ {_s.Server}:{_s.Ports}{label}  ·  {_s.Streams} streams  ·  {Durations.Format(_s.DurationSec)}  ·  {(_s.Download ? "download" : "upload")}";
        }

        string state = _runner.IsRunning || _runner.Message.Length > 0 ? _runner.Message : "";
        if (_note.Length > 0 && !_installing && Stopwatch.GetElapsedTime(_noteAt).TotalSeconds > 10) _note = "";
        if (_note.Length > 0) { state = _note; }
        int stateColor = _note.Length > 0 ? _noteColor : _runner.IsRunning ? Pal.Green : Pal.Muted;

        int room = W - 4 - (state.Length > 0 ? state.Length + 3 : 0);
        if (setup.Length > room) setup = setup[..Math.Max(0, room - 1)] + "…";
        g.Put(2, 1, setup, color);
        if (state.Length > 0)
        {
            if (state.Length > W - 6) state = state[..(W - 7)] + "…";
            g.Put(Math.Max(2, W - 2 - state.Length), 1, state, stateColor);
        }
    }
}

/// <summary>One-line text input shown in the footer.</summary>
sealed class Prompt(string label, string initial, Func<string, string?> submit, Action close)
{
    string _text = initial;
    string _error = "";

    public void OnKey(ConsoleKeyInfo k)
    {
        switch (k.Key)
        {
            case ConsoleKey.Escape: close(); return;
            case ConsoleKey.Enter:
                var err = submit(_text.Trim());
                if (err == null) close(); else _error = err;
                return;
            case ConsoleKey.Backspace:
                if (_text.Length > 0) _text = _text[..^1];
                return;
        }
        if (!char.IsControl(k.KeyChar) && _text.Length < 60) { _text += k.KeyChar; _error = ""; }
    }

    public void Render(Grid g, int row, int W)
    {
        string head = $" {label}: ";
        g.Put(1, row, head, Pal.Text, Pal.TabBg, bold: true);
        int x = 1 + head.Length + 1;
        g.Put(x, row, _text, Pal.Input, bold: true);
        g.Set(x + _text.Length, row, '▏', Pal.Accent);
        string hint = _error.Length > 0 ? _error : "Enter save · Esc cancel";
        g.Put(Math.Max(x + _text.Length + 3, W - 2 - hint.Length), row, hint, _error.Length > 0 ? Pal.Red : Pal.Dim);
    }
}

/// <summary>Owns the console: alternate screen, hidden cursor, VT output and size.</summary>
sealed class Terminal : IDisposable
{
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);
    [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr h, out uint mode);
    [DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr h, uint mode);
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

    readonly Stream _out = Console.OpenStandardOutput();

    public Terminal()
    {
        if (OperatingSystem.IsWindows())
        {
            var h = GetStdHandle(-11);
            if (GetConsoleMode(h, out uint mode)) SetConsoleMode(h, mode | 0x0004); // ENABLE_VIRTUAL_TERMINAL_PROCESSING
            timeBeginPeriod(1); // default Windows sleep granularity is ~15.6 ms: too coarse for 60 fps
        }
        Console.OutputEncoding = Encoding.UTF8;
        Write("\x1b[?1049h\x1b[?25l\x1b[2J");
    }

    public bool KeyAvailable => !Console.IsInputRedirected && Console.KeyAvailable;

    public (int W, int H) Size()
    {
        try
        {
            int w = Console.WindowWidth, h = Console.WindowHeight;
            if (w > 0 && h > 0) return (w, h);
        }
        catch (IOException) { }
        return (120, 40);
    }

    public void Clear() => Write("\x1b[0m\x1b[2J");

    /// <summary>
    /// Writes one frame inside a "synchronized update" (DEC mode 2026), so terminals that support it show the
    /// whole frame at once instead of painting it as it arrives. Terminals without it ignore the codes.
    /// </summary>
    public void WriteFrame(string diff)
    {
        if (diff.Length > 0) Write("\x1b[?2026h" + diff + "\x1b[?2026l");
    }

    public void Write(string s)
    {
        if (s.Length == 0) return;
        _out.Write(Encoding.UTF8.GetBytes(s));
        _out.Flush();
    }

    public void Dispose()
    {
        Write("\x1b[0m\x1b[?25h\x1b[?1049l");
        _out.Dispose();
        if (OperatingSystem.IsWindows()) timeEndPeriod(1);
    }
}

/// <summary>With --trace: logs the achieved frame rate and slowest frame every 5 seconds.</summary>
sealed class FrameStats
{
    long _since = Stopwatch.GetTimestamp();
    int _frames;
    double _worstMs;
    bool _moving;

    public void Frame(long frameStart, bool moving)
    {
        if (ConsoleControl.Trace is not { } trace) return;
        _frames++;
        _moving |= moving;
        _worstMs = Math.Max(_worstMs, Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds);
        double secs = Stopwatch.GetElapsedTime(_since).TotalSeconds;
        if (secs < 5) return;
        trace($"frames: {_frames / secs:0.0} fps, slowest {_worstMs:0.0} ms{(_moving ? "" : " (idle)")}");
        _since = Stopwatch.GetTimestamp();
        _frames = 0;
        _worstMs = 0;
        _moving = false;
    }
}
