using System.ComponentModel;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace IperfDash;

public partial class ServerPickerWindow : Window
{
    readonly AppSettings _settings;
    readonly CancellationTokenSource _cts = new();
    List<PublicServer> _servers = new();
    DataGridCollectionView? _view;

    public string ChosenHost { get; private set; } = "";
    public string ChosenPorts { get; private set; } = "";
    public string ChosenLabel { get; private set; } = "";
    public bool ChosenNoReverse { get; private set; }

    // Designer only.
    public ServerPickerWindow() : this(new AppSettings()) { }

    public ServerPickerWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        HostBox.Text = settings.Server;
        PortsBox.Text = settings.Ports;

        SearchBox.TextChanged += (_, _) => _view?.Refresh();
        ServerGrid.SelectionChanged += (_, _) =>
        {
            if (ServerGrid.SelectedItem is PublicServer s)
            {
                HostBox.Text = s.Host;
                PortsBox.Text = s.Ports;
                ChosenText.Text = s.Label + (s.SupportsReverse ? "" : "   ·   download (-R) not listed");
            }
        };
        ServerGrid.DoubleTapped += (_, e) =>
        {
            if (ServerGrid.SelectedItem is PublicServer && e.Source is Control { DataContext: PublicServer }) Accept();
        };
        HostBox.TextChanged += (_, _) =>
        {
            if (ServerGrid.SelectedItem is PublicServer s && s.Host != (HostBox.Text ?? "").Trim()) ChosenText.Text = "custom server";
        };
        OkBtn.Click += (_, _) => Accept();
        CancelBtn.Click += (_, _) => Close(false);
        RefreshBtn.Click += (_, _) => _ = LoadAsync(refresh: true);
        ProbeBtn.Click += (_, _) => _ = ProbeAsync();
        BenchBtn.Click += (_, _) => _ = BenchmarkAsync();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Down && SearchBox.IsFocused && _view is { Count: > 0 })
            {
                ServerGrid.SelectedIndex = Math.Max(0, ServerGrid.SelectedIndex);
                ServerGrid.Focus();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);

        Opened += (_, _) => { SearchBox.Focus(); _ = LoadAsync(refresh: false); };
        Closed += (_, _) => _cts.Cancel();
    }

    async Task LoadAsync(bool refresh)
    {
        RefreshBtn.IsEnabled = ProbeBtn.IsEnabled = BenchBtn.IsEnabled = false;
        StatusText.Text = "Loading the server list…";
        var r = await ServerList.LoadAsync(_settings.ServerListUrl, refresh, _cts.Token);
        _servers = r.Servers;
        _view = new DataGridCollectionView(_servers) { Filter = Matches };
        ServerGrid.ItemsSource = _view;
        SourceText.Text = $"Source: {_settings.ServerListUrl}";

        string when = r.FetchedUtc == DateTime.MinValue ? "" : $"updated {r.FetchedUtc.ToLocalTime():g}";
        StatusText.Text = r.Servers.Count == 0
            ? $"Couldn't load the list ({r.Error}). You can still type a host and ports below."
            : $"{r.Servers.Count} public servers · {when}{(r.FromCache ? " (cached)" : "")}"
              + (r.Error != null ? $" · refresh failed: {r.Error}" : "")
              + " · Tip: \"Measure distance\" finds the closest; nearby servers are usually steadier, but try a few — closest isn't always fastest.";

        var current = _servers.FirstOrDefault(s => s.Host == _settings.Server);
        if (current != null) { ServerGrid.SelectedItem = current; ServerGrid.ScrollIntoView(current, null); }
        RefreshBtn.IsEnabled = ProbeBtn.IsEnabled = BenchBtn.IsEnabled = true;
    }

    bool Matches(object o)
    {
        var q = (SearchBox.Text ?? "").Trim();
        if (q.Length == 0) return true;
        var s = (PublicServer)o;
        foreach (var term in q.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            bool hit = s.Host.Contains(term, StringComparison.OrdinalIgnoreCase)
                       || s.Country.Contains(term, StringComparison.OrdinalIgnoreCase)
                       || s.Site.Contains(term, StringComparison.OrdinalIgnoreCase)
                       || s.Provider.Contains(term, StringComparison.OrdinalIgnoreCase)
                       || s.Continent.Contains(term, StringComparison.OrdinalIgnoreCase);
            if (!hit) return false;
        }
        return true;
    }

    /// <summary>Re-reads the rows (latencies change underneath) while keeping the selection.</summary>
    void RefreshRows()
    {
        var selected = ServerGrid.SelectedItem;
        _view?.Refresh();
        if (selected != null) ServerGrid.SelectedItem = selected;
    }

    async Task ProbeAsync()
    {
        var targets = _view?.Cast<PublicServer>().ToList() ?? new List<PublicServer>();
        if (targets.Count == 0) return;
        ProbeBtn.IsEnabled = RefreshBtn.IsEnabled = BenchBtn.IsEnabled = false;
        int done = 0;
        var refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        refresh.Tick += (_, _) =>
        {
            StatusText.Text = $"Measuring distance… {done}/{targets.Count}";
            RefreshRows();
        };
        refresh.Start();
        try
        {
            await ServerList.ProbeAllAsync(targets, _ => Interlocked.Increment(ref done), _cts.Token);
        }
        catch (OperationCanceledException) { return; }
        finally { refresh.Stop(); }

        _view!.SortDescriptions.Clear();
        _view.SortDescriptions.Add(DataGridSortDescription.FromPath(nameof(PublicServer.LatencySort), ListSortDirection.Ascending));
        RefreshRows();
        int reachable = targets.Count(t => t.LatencyMs > 0);
        StatusText.Text = $"Measured {targets.Count} servers ({reachable} replied). Closest first – pick one and press \"Use this server\".";
        if (_view.Count > 0) { ServerGrid.SelectedIndex = 0; ServerGrid.ScrollIntoView(ServerGrid.SelectedItem, null); }
        ProbeBtn.IsEnabled = RefreshBtn.IsEnabled = BenchBtn.IsEnabled = true;
    }

    /// <summary>Benchmarks the servers shown (so a search like "europe" narrows it) and uses the one picked.</summary>
    internal async Task BenchmarkAsync()
    {
        var shown = _view?.Cast<PublicServer>().ToList() ?? new List<PublicServer>();
        var dlg = new BenchmarkWindow(_settings, shown);
        bool ok = await dlg.ShowDialog<bool>(this);
        RefreshRows(); // the benchmark measured distances
        if (!ok || dlg.Chosen is not { } s) return;
        ServerGrid.SelectedItem = s;
        ServerGrid.ScrollIntoView(s, null);
        HostBox.Text = s.Host;
        PortsBox.Text = s.Ports;
        Accept();
    }

    void Accept()
    {
        string host = (HostBox.Text ?? "").Trim();
        string ports = (PortsBox.Text ?? "").Trim();
        if (host.Length == 0 || host.Any(char.IsWhiteSpace))
        {
            ChosenText.Text = "Enter a host name or IP address";
            HostBox.Focus();
            return;
        }
        if (PortList.Parse(ports) == null)
        {
            ChosenText.Text = "Ports must look like 5201, 5201-5210 or 5201,5203";
            PortsBox.Focus();
            return;
        }
        var listed = _servers.FirstOrDefault(s => s.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
        ChosenHost = host;
        ChosenPorts = ports;
        ChosenLabel = listed?.Label ?? "";
        ChosenNoReverse = listed != null && !listed.SupportsReverse;
        Close(true);
    }
}
