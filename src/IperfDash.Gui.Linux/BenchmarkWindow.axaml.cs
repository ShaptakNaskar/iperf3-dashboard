using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Threading;

namespace IperfDash;

/// <summary>Benchmarks the public servers (see <see cref="ServerBenchmark"/>) and lets the user pick the fastest.</summary>
public partial class BenchmarkWindow : Window
{
    readonly AppSettings _settings;
    readonly List<PublicServer> _servers;
    readonly ServerBenchmark _bench = new();
    readonly CancellationTokenSource _cts = new();
    readonly List<ScoreRow> _rows = new();
    readonly DataGridCollectionView _view;
    bool _closeAfterStop, _acceptAfterStop, _refreshQueued;
    ServerScore? _selected;

    public PublicServer? Chosen { get; private set; }

    // Designer only.
    public BenchmarkWindow() : this(new AppSettings(), new List<PublicServer>()) { }

    public BenchmarkWindow(AppSettings settings, List<PublicServer> servers)
    {
        InitializeComponent();
        _settings = settings;
        _servers = servers;
        _view = new DataGridCollectionView(_rows);
        ResultGrid.ItemsSource = _view;

        QuickBtn.IsCheckedChanged += (_, _) => UpdateScopeText();
        ExtendedBtn.IsCheckedChanged += (_, _) => UpdateScopeText();
        CombinedBtn.IsCheckedChanged += (_, _) => { if (CombinedBtn.IsChecked == true) _bench.SetRank(BenchmarkRank.Combined); };
        RankDownBtn.IsCheckedChanged += (_, _) => { if (RankDownBtn.IsChecked == true) _bench.SetRank(BenchmarkRank.Download); };
        RankUpBtn.IsCheckedChanged += (_, _) => { if (RankUpBtn.IsChecked == true) _bench.SetRank(BenchmarkRank.Upload); };
        StartBtn.Click += (_, _) => ToggleRun();
        OkBtn.Click += (_, _) => _ = AcceptAsync();
        CancelBtn.Click += (_, _) => Close(false);
        Chart.RowClicked += Select;
        ResultGrid.SelectionChanged += (_, _) =>
        {
            if (ResultGrid.SelectedItem is ScoreRow r && !ReferenceEquals(r.Score, _selected)) Select(r.Score);
        };
        ResultGrid.DoubleTapped += (_, e) =>
        {
            if (ResultGrid.SelectedItem is ScoreRow && e.Source is Control { DataContext: ScoreRow }) _ = AcceptAsync();
        };
        _bench.Changed += () =>
        {
            if (_refreshQueued) return;
            _refreshQueued = true;
            Dispatcher.UIThread.Post(() => { _refreshQueued = false; Refresh(); }, DispatcherPriority.Background);
        };

        Opened += (_, _) => { UpdateScopeText(); Refresh(); };
        Closing += OnClosing;
        Closed += (_, _) => _cts.Cancel();
    }

    BenchmarkScope Scope => ExtendedBtn.IsChecked == true ? BenchmarkScope.Extended : BenchmarkScope.Quick;

    BenchmarkRank Rank =>
        RankDownBtn.IsChecked == true ? BenchmarkRank.Download : RankUpBtn.IsChecked == true ? BenchmarkRank.Upload : BenchmarkRank.Combined;

    void UpdateScopeText()
    {
        ScopeText.Text = ServerBenchmark.Describe(Scope, _servers.Count)
                         + $". Each server gets a {ServerBenchmark.Round1Sec}s download and upload test, then the best {ServerBenchmark.FinalistCount} are tested again for {ServerBenchmark.Round2Sec}s each way."
                         + $" Uses your {_settings.Streams} stream{(_settings.Streams == 1 ? "" : "s")}. Public servers are shared: one test runs at a time.";
    }

    /// <summary>Starts a run with the given scope (used by --benchmark).</summary>
    public void Start(BenchmarkScope scope)
    {
        (scope == BenchmarkScope.Extended ? ExtendedBtn : QuickBtn).IsChecked = true;
        if (!_bench.IsRunning) _ = RunAsync();
    }

    void ToggleRun()
    {
        if (_bench.IsRunning) { _bench.Stop(); return; }
        _ = RunAsync();
    }

    async Task RunAsync()
    {
        string? iperf = IperfTool.Find(_settings.IperfPath);
        if (iperf == null)
        {
            StatusText.Text = "iperf3 wasn't found. Install or locate it from the main window first.";
            return;
        }
        if (_servers.Count == 0)
        {
            StatusText.Text = "The server list is empty. Refresh it in the server picker first.";
            return;
        }
        _selected = null;
        Chosen = null;
        var task = _bench.RunAsync(iperf, _settings, _servers, Scope, Rank, _cts.Token);
        UpdateButtons();
        try { await task; }
        finally
        {
            UpdateButtons();
            if (_selected == null && _bench.Results.FirstOrDefault(s => s.Worked) is { } best) Select(best);
            Refresh();
            if (_acceptAfterStop) Close(true);
            else if (_closeAfterStop) Close(false);
        }
    }

    void UpdateButtons()
    {
        bool running = _bench.IsRunning;
        StartBtn.Content = running ? "■   Stop" : "▶   Start benchmark";
        StartBtn.Background = running ? MainWindow.Red : MainWindow.Blue;
        ScopePanel.IsEnabled = !running;
    }

    void Refresh()
    {
        var results = _bench.Results;
        var finalists = results.Where(s => s.Finalist).ToList();
        var shown = finalists.Count > 0 ? finalists : results.Where(s => s.Tested).Take(ServerBenchmark.FinalistCount).ToList();
        ChartTitle.Text = finalists.Count > 0
            ? $"TOP {finalists.Count}  ·  TESTED TWICE"
            : shown.Count > 0 ? "LEADING SO FAR  ·  ROUND 1" : $"TOP {ServerBenchmark.FinalistCount}";
        Chart.SetRows(shown, _selected, _bench.IsRunning ? "Waiting for the first results…" : "Press Start to find the fastest servers for your connection");

        _rows.Clear();
        _rows.AddRange(results.Select(r => new ScoreRow(r)));
        _view.Refresh();
        ResultGrid.SelectedItem = _rows.FirstOrDefault(r => ReferenceEquals(r.Score, _selected));

        StatusText.Text = _bench.Message;
        ProgressBar.Width = Math.Clamp(_bench.Progress, 0, 1) * ProgressTrack.Bounds.Width;
        OkBtn.IsEnabled = _selected != null;
    }

    void Select(ServerScore s)
    {
        _selected = s;
        ChosenText.Text = $"{s.Name}   ·   {ServerBenchmark.Summary(s)}" + (s.Server.SupportsReverse ? "" : "   ·   download (-R) not listed");
        Refresh();
    }

    async Task AcceptAsync()
    {
        if (_selected == null) return;
        if (_bench.IsRunning)
        {
            if (!await ConfirmDialog.ShowAsync(this, "Benchmark servers", "The benchmark is still running.\n\nStop it and use this server?")) return;
            Chosen = _selected.Server;
            _acceptAfterStop = true; // closes once iperf3 has stopped and freed the server's port
            _bench.Stop();
            return;
        }
        Chosen = _selected.Server;
        Close(true);
    }

    void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_bench.IsRunning) return;
        e.Cancel = true; // stop cleanly first (frees the server's port), close when the run returns
        _closeAfterStop = true;
        _bench.Stop();
    }
}
