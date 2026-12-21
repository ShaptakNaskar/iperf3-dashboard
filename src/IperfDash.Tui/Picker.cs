namespace IperfDash;

/// <summary>
/// Full-screen server chooser: type to filter, arrows to move, F2 to measure distance, F3 to benchmark, Tab for a custom host.
/// </summary>
sealed class Picker
{
    public readonly record struct Choice(string Host, string Ports, string Label);

    readonly AppSettings _s;
    readonly Action<Choice?> _done;
    readonly CancellationTokenSource _cts = new();
    readonly object _gate = new();

    List<PublicServer> _all = new();
    List<PublicServer> _view = new();
    string _filter = "";
    int _sel, _scroll;
    string _status = "Loading the server list…";
    bool _probing, _sorted;
    int _probed;

    // custom host entry
    bool _custom;
    string _host = "", _ports = "";
    bool _editingPorts;
    string _error = "";

    BenchView? _bench;

    /// <summary>A benchmark is running (it must stop before the app quits).</summary>
    public bool Busy => _bench?.IsRunning == true;

    public Picker(AppSettings s, Action<Choice?> done)
    {
        _s = s;
        _done = done;
        _host = s.Server;
        _ports = s.Ports;
        Loaded = LoadAsync(false);
    }

    /// <summary>Completes once the server list has been loaded.</summary>
    public Task Loaded { get; }

    async Task LoadAsync(bool refresh)
    {
        var r = await ServerList.LoadAsync(_s.ServerListUrl, refresh, _cts.Token);
        lock (_gate)
        {
            _all = r.Servers;
            _sorted = false;
            Apply();
            int cur = _view.FindIndex(x => x.Host == _s.Server);
            if (cur >= 0) _sel = cur;
            _status = r.Servers.Count == 0
                ? $"Couldn't load the list ({r.Error}). Press Tab to enter a server yourself."
                : $"{r.Servers.Count} servers{(r.FromCache ? " (cached)" : "")}" + (r.Error != null ? $" · refresh failed: {r.Error}" : "");
        }
    }

    void Apply()
    {
        var terms = _filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<PublicServer> q = _all.Where(s => terms.All(t =>
            s.Host.Contains(t, StringComparison.OrdinalIgnoreCase) || s.Country.Contains(t, StringComparison.OrdinalIgnoreCase)
            || s.Site.Contains(t, StringComparison.OrdinalIgnoreCase) || s.Provider.Contains(t, StringComparison.OrdinalIgnoreCase)
            || s.Continent.Contains(t, StringComparison.OrdinalIgnoreCase)));
        if (_sorted) q = q.OrderBy(s => s.LatencySort);
        _view = q.ToList();
        _sel = Math.Clamp(_sel, 0, Math.Max(0, _view.Count - 1));
    }

    /// <summary>Opens the benchmark over the servers shown (so a filter like "europe" narrows it).</summary>
    public void Benchmark(BenchmarkScope? startScope = null)
    {
        lock (_gate)
        {
            _bench = new BenchView(_s, _view.ToList(), chosen =>
            {
                lock (_gate)
                {
                    _bench = null;
                    if (chosen != null) Close(new Choice(chosen.Host, chosen.Ports, chosen.Label));
                }
            });
            if (startScope is { } scope) _bench.Start(scope);
        }
    }

    /// <summary>Stops a running benchmark (on quit).</summary>
    public void StopBenchmark() => _bench?.Stop();

    void Close(Choice? c)
    {
        _cts.Cancel();
        _done(c);
    }

    public void OnKey(ConsoleKeyInfo k)
    {
        lock (_gate)
        {
            if (_bench != null) { _bench.OnKey(k); return; }
            if (_custom) { OnCustomKey(k); return; }
            switch (k.Key)
            {
                case ConsoleKey.Escape: Close(null); return;
                case ConsoleKey.Enter:
                    if (_view.Count > 0)
                    {
                        var s = _view[_sel];
                        Close(new Choice(s.Host, s.Ports, s.Label));
                    }
                    return;
                case ConsoleKey.UpArrow: _sel = Math.Max(0, _sel - 1); return;
                case ConsoleKey.DownArrow: _sel = Math.Min(Math.Max(0, _view.Count - 1), _sel + 1); return;
                case ConsoleKey.PageUp: _sel = Math.Max(0, _sel - 10); return;
                case ConsoleKey.PageDown: _sel = Math.Min(Math.Max(0, _view.Count - 1), _sel + 10); return;
                case ConsoleKey.Home: _sel = 0; return;
                case ConsoleKey.End: _sel = Math.Max(0, _view.Count - 1); return;
                case ConsoleKey.Tab:
                    _custom = true;
                    _editingPorts = false;
                    if (_view.Count > 0) { _host = _view[_sel].Host; _ports = _view[_sel].Ports; }
                    return;
                case ConsoleKey.F5: _status = "Refreshing…"; _ = LoadAsync(true); return;
                case ConsoleKey.F2: Probe(); return;
                case ConsoleKey.F3: if (!_probing) Benchmark(); return;
                case ConsoleKey.Backspace:
                    if (_filter.Length > 0) { _filter = _filter[..^1]; Apply(); }
                    return;
            }
            if (!char.IsControl(k.KeyChar) && _filter.Length < 40) { _filter += k.KeyChar; _sel = 0; Apply(); }
        }
    }

    void OnCustomKey(ConsoleKeyInfo k)
    {
        switch (k.Key)
        {
            case ConsoleKey.Escape: _custom = false; _error = ""; return;
            case ConsoleKey.Tab: _editingPorts = !_editingPorts; return;
            case ConsoleKey.Enter:
                string host = _host.Trim(), ports = _ports.Trim();
                if (host.Length == 0 || host.Any(char.IsWhiteSpace)) { _error = "Enter a host name or IP"; _editingPorts = false; return; }
                if (PortList.Parse(ports) == null) { _error = "Ports: 5201, 5201-5210 or 5201,5203"; _editingPorts = true; return; }
                var listed = _all.FirstOrDefault(s => s.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
                Close(new Choice(host, ports, listed?.Label ?? ""));
                return;
            case ConsoleKey.Backspace:
                if (_editingPorts) { if (_ports.Length > 0) _ports = _ports[..^1]; }
                else if (_host.Length > 0) _host = _host[..^1];
                return;
        }
        if (char.IsControl(k.KeyChar)) return;
        _error = "";
        if (_editingPorts) { if (_ports.Length < 40) _ports += k.KeyChar; }
        else if (_host.Length < 80) _host += k.KeyChar;
    }

    void Probe()
    {
        if (_probing || _view.Count == 0) return;
        _probing = true;
        _probed = 0;
        var targets = _view.ToList();
        _ = Task.Run(async () =>
        {
            try
            {
                await ServerList.ProbeAllAsync(targets, _ => Interlocked.Increment(ref _probed), _cts.Token);
                lock (_gate)
                {
                    _sorted = true;
                    Apply();
                    _sel = 0;
                    _status = $"Measured {targets.Count} servers, closest first";
                }
            }
            catch (OperationCanceledException) { }
            finally { _probing = false; }
        });
    }

    public void Render(Grid g, int x, int y, int w, int h)
    {
        lock (_gate)
        {
            if (_bench != null) { _bench.Render(g, x, y, w, h); return; }
            for (int r = 0; r < h; r++) g.Put(x, y + r, new string(' ', w), Pal.Text, Pal.PanelBg);
            g.Put(x + 2, y, " Choose a server ", Pal.Text, Pal.TabBg, bold: true);
            string keys = _custom
                ? "Tab switch field · Enter use · Esc back to list"
                : "type to filter · ↑↓ select · Enter use · F2 distance · F3 benchmark · Tab custom host · F5 refresh · Esc cancel";
            g.Put(x + 21, y, keys, Pal.Muted, Pal.PanelBg);

            g.Put(x + 2, y + 2, "Filter: ", Pal.Dim, Pal.PanelBg, bold: true);
            g.Put(x + 10, y + 2, _filter, Pal.Input, Pal.PanelBg, bold: true);
            if (!_custom) g.Set(x + 10 + _filter.Length, y + 2, '▏', Pal.Accent, Pal.PanelBg);
            string status = _probing ? $"Measuring distance… {_probed}/{_view.Count}" : _status;
            g.Put(Math.Max(x + 30, x + w - 2 - status.Length), y + 2, status, Pal.Muted, Pal.PanelBg);

            int hostW = Math.Max(16, w - 2 - 8 - 4 - 20 - 22 - 12 - 6);
            g.Put(x + 2, y + 4, Row("Distance", "CC", "City", "Provider", "Host", "Ports", hostW), Pal.Dim, Pal.PanelBg, bold: true);

            int listTop = y + 5, listRows = h - 5 - (_custom ? 4 : 1);
            if (_sel < _scroll) _scroll = _sel;
            if (_sel >= _scroll + listRows) _scroll = _sel - listRows + 1;
            _scroll = Math.Clamp(_scroll, 0, Math.Max(0, _view.Count - listRows));
            for (int i = 0; i < listRows && _scroll + i < _view.Count; i++)
            {
                var s = _view[_scroll + i];
                bool sel = _scroll + i == _sel && !_custom;
                string line = Row(s.LatencyText, s.Country, s.Site, s.Provider, s.Host, s.Ports, hostW);
                g.Put(x + 1, listTop + i, sel ? "▸" : " ", Pal.Accent, Pal.PanelBg);
                g.Put(x + 2, listTop + i, line.PadRight(w - 4), sel ? Pal.Head : Pal.Text, sel ? Pal.TabBg : Pal.PanelBg, sel);
            }
            if (_view.Count == 0 && _all.Count > 0) g.Put(x + 4, listTop + 1, "No servers match the filter.", Pal.Muted, Pal.PanelBg);

            if (_custom)
            {
                int cy = y + h - 3;
                g.Put(x + 2, cy, "Host: ", Pal.Dim, Pal.PanelBg, bold: true);
                g.Put(x + 8, cy, _host, Pal.Input, _editingPorts ? Pal.PanelBg : Pal.TabBg, bold: true);
                g.Put(x + 10 + Math.Max(_host.Length, 30), cy, "Ports: ", Pal.Dim, Pal.PanelBg, bold: true);
                int px = x + 17 + Math.Max(_host.Length, 30);
                g.Put(px, cy, _ports, Pal.Input, _editingPorts ? Pal.TabBg : Pal.PanelBg, bold: true);
                if (_error.Length > 0) g.Put(x + 2, cy + 1, _error, Pal.Red, Pal.PanelBg);
            }
        }

        static string Row(string lat, string cc, string city, string prov, string host, string ports, int hostW) =>
            $"{Fit(lat, 8),8}  {Fit(cc, 3),-3} {Fit(city, 19),-19} {Fit(prov, 21),-21} {Fit(host, hostW).PadRight(hostW)} {Fit(ports, 12)}";

        static string Fit(string s, int n) => s.Length <= n ? s : s[..Math.Max(0, n - 1)] + "…";
    }
}
