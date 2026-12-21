namespace IperfDash;

/// <summary>
/// Full-screen server benchmark (see <see cref="ServerBenchmark"/>): a bar chart of the leaders and a list of all
/// results. Enter starts it, and once there are results Enter uses the selected server.
/// </summary>
sealed class BenchView
{
    readonly AppSettings _s;
    readonly List<PublicServer> _servers;
    readonly Action<PublicServer?> _done;
    readonly ServerBenchmark _bench = new();
    readonly object _gate = new();

    BenchmarkScope _scope = BenchmarkScope.Quick;
    ServerScore? _selected;
    PublicServer? _closeWith;
    bool _closing;
    int _scroll;
    string _note = "";

    public BenchView(AppSettings s, List<PublicServer> servers, Action<PublicServer?> done)
    {
        _s = s;
        _servers = servers;
        _done = done;
    }

    public bool IsRunning => _bench.IsRunning;

    /// <summary>Stops a run (on quit); the view closes itself once iperf3 has stopped.</summary>
    public void Stop()
    {
        lock (_gate) Close(null);
    }

    public void Start(BenchmarkScope scope)
    {
        lock (_gate)
        {
            _scope = scope;
            if (_bench.IsRunning) return;
            string? iperf = IperfTool.Find(_s.IperfPath);
            if (iperf == null) { _note = "iperf3 not found – press i on the dashboard to get it"; return; }
            if (_servers.Count == 0) { _note = "The server list is empty"; return; }
            _note = "";
            _selected = null;
            var task = _bench.RunAsync(iperf, _s, _servers, scope, _bench.RankBy);
            _ = task.ContinueWith(_ =>
            {
                bool closing;
                lock (_gate)
                {
                    _selected ??= _bench.Results.FirstOrDefault(r => r.Worked);
                    closing = _closing;
                }
                if (closing) _done(_closeWith); // outside the lock: the picker takes its own
            });
        }
    }

    /// <summary>Stops a run (cleanly, freeing the server's port), then closes with <paramref name="chosen"/>.</summary>
    void Close(PublicServer? chosen)
    {
        if (_bench.IsRunning)
        {
            _closing = true;
            _closeWith = chosen;
            _note = "Stopping…";
            _bench.Stop();
        }
        else _done(chosen);
    }

    public void OnKey(ConsoleKeyInfo k)
    {
        lock (_gate)
        {
            if (_closing) return;
            var rows = _bench.Results;
            int idx = _selected == null ? -1 : rows.IndexOf(_selected);
            char c = char.ToLowerInvariant(k.KeyChar);
            switch (k.Key)
            {
                case ConsoleKey.Escape: Close(null); return;
                case ConsoleKey.Enter:
                    if (_selected != null && _selected.Tested) Close(_selected.Server);
                    else if (!_bench.IsRunning) Start(_scope);
                    return;
                case ConsoleKey.Tab:
                    if (!_bench.IsRunning) _scope = _scope == BenchmarkScope.Quick ? BenchmarkScope.Extended : BenchmarkScope.Quick;
                    return;
                case ConsoleKey.UpArrow: Move(rows, Math.Max(0, idx - 1)); return;
                case ConsoleKey.DownArrow: Move(rows, Math.Min(rows.Count - 1, idx + 1)); return;
                case ConsoleKey.PageUp: Move(rows, Math.Max(0, idx - 10)); return;
                case ConsoleKey.PageDown: Move(rows, Math.Min(rows.Count - 1, idx + 10)); return;
                case ConsoleKey.Home: Move(rows, 0); return;
            }
            if (c == 's')
            {
                if (_bench.IsRunning) _bench.Stop();
                else Start(_scope);
            }
            else if (c == 'r')
            {
                _bench.SetRank(_bench.RankBy switch
                {
                    BenchmarkRank.Combined => BenchmarkRank.Download,
                    BenchmarkRank.Download => BenchmarkRank.Upload,
                    _ => BenchmarkRank.Combined,
                });
            }
        }

        void Move(List<ServerScore> rows, int i)
        {
            if (i >= 0 && i < rows.Count) _selected = rows[i];
        }
    }

    public void Render(Grid g, int x, int y, int w, int h)
    {
        lock (_gate)
        {
            for (int r = 0; r < h; r++) g.Put(x, y + r, new string(' ', w), Pal.Text, Pal.PanelBg);
            g.Put(x + 2, y, " Benchmark servers ", Pal.Text, Pal.TabBg, bold: true);
            bool running = _bench.IsRunning;
            string keys = running
                ? "s stop · r rank by · ↑↓ select · Enter stop and use · Esc stop and back"
                : "Enter/s start · Tab quick/extended · r rank by · ↑↓ select · Enter use · Esc back";
            g.Put(x + 23, y, keys, Pal.Muted, Pal.PanelBg);

            // ---- options and progress ----
            int cx = x + 2;
            g.Put(cx, y + 2, "Test: ", Pal.Dim, Pal.PanelBg, bold: true);
            cx += 6;
            foreach (var sc in new[] { BenchmarkScope.Quick, BenchmarkScope.Extended })
            {
                string t = $" {sc} ";
                bool sel = sc == _scope;
                g.Put(cx, y + 2, t, sel ? Pal.Head : Pal.Muted, sel ? Pal.TabBg : Pal.PanelBg, sel);
                cx += t.Length + 1;
            }
            cx += 3;
            g.Put(cx, y + 2, "Rank by: ", Pal.Dim, Pal.PanelBg, bold: true);
            cx += 9;
            foreach (var (rk, label) in new[] { (BenchmarkRank.Combined, "↓↑ Both"), (BenchmarkRank.Download, "↓ Download"), (BenchmarkRank.Upload, "↑ Upload") })
            {
                string t = $" {label} ";
                bool sel = rk == _bench.RankBy;
                g.Put(cx, y + 2, t, sel ? Pal.Head : Pal.Muted, sel ? Pal.TabBg : Pal.PanelBg, sel);
                cx += t.Length + 1;
            }
            g.Put(x + 2, y + 3, Fit(ServerBenchmark.Describe(_scope, _servers.Count)
                + $" · {ServerBenchmark.Round1Sec}s each way, then the best {ServerBenchmark.FinalistCount} again for {ServerBenchmark.Round2Sec}s · {_s.Streams} streams", w - 4), Pal.Muted, Pal.PanelBg);

            string status = _note.Length > 0 ? _note : _bench.Message;
            g.Put(x + 2, y + 4, Fit(status, w - 4), _note.Length > 0 ? Pal.Amber : running ? Pal.Green : Pal.Text, Pal.PanelBg);
            int barW = w - 4, filled = (int)Math.Round(Math.Clamp(_bench.Progress, 0, 1) * barW);
            for (int i = 0; i < barW; i++) g.Set(x + 2 + i, y + 5, '━', i < filled ? Pal.Accent : Pal.Track, Pal.PanelBg);

            // ---- chart: leaders, download and upload bars ----
            var results = _bench.Results;
            var finalists = results.Where(r => r.Finalist).ToList();
            var shown = finalists.Count > 0 ? finalists : results.Where(r => r.Tested).Take(ServerBenchmark.FinalistCount).ToList();
            string title = finalists.Count > 0 ? $"TOP {finalists.Count} · TESTED TWICE" : shown.Count > 0 ? "LEADING SO FAR · ROUND 1" : $"TOP {ServerBenchmark.FinalistCount}";
            g.Put(x + 2, y + 7, title, Pal.Dim, Pal.PanelBg, bold: true);
            g.Put(x + 2 + title.Length + 3, y + 7, "━", Pal.Blue, Pal.PanelBg);
            g.Put(x + 4 + title.Length + 3, y + 7, "download", Pal.Muted, Pal.PanelBg);
            g.Put(x + 14 + title.Length + 3, y + 7, "━", Pal.Green, Pal.PanelBg);
            g.Put(x + 16 + title.Length + 3, y + 7, "upload   (Mbps)", Pal.Muted, Pal.PanelBg);

            int chartTop = y + 8, nameW = Math.Min(30, w / 3), valW = 8;
            int trackW = Math.Max(10, w - 4 - nameW - 4 - valW);
            double max = Math.Max(1, shown.Count > 0 ? shown.Max(r => Math.Max(r.Down, r.Up)) : 1);
            for (int i = 0; i < ServerBenchmark.FinalistCount; i++)
            {
                int ry = chartTop + i * 2;
                if (i >= shown.Count)
                {
                    if (i == 0) g.Put(x + 4, ry, running ? "Waiting for the first results…" : "Press Enter to find the fastest servers for your connection", Pal.Muted, Pal.PanelBg);
                    continue;
                }
                var r = shown[i];
                bool sel = ReferenceEquals(r, _selected);
                g.Put(x + 1, ry, sel ? "▸" : " ", Pal.Accent, Pal.PanelBg);
                g.Put(x + 2, ry, Fit($"{(r.Rank > 0 ? r.Rank + ". " : "")}{r.Name}", nameW), sel ? Pal.Head : Pal.Text, Pal.PanelBg, true);
                g.Put(x + 2, ry + 1, Fit(r.Host, nameW), Pal.Dim, Pal.PanelBg);
                Bar(ry, r.Down, Pal.Blue);
                Bar(ry + 1, r.Up, Pal.Green);
            }

            void Bar(int row, double v, int color)
            {
                int bx = x + 2 + nameW + 2;
                int n = v > 0 ? Math.Max(1, (int)Math.Round(v / max * trackW)) : 0;
                for (int i = 0; i < trackW; i++) g.Set(bx + i, row, i < n ? '━' : '─', i < n ? color : Pal.Track, Pal.PanelBg);
                string t = v < 0 ? "–" : v == 0 ? "failed" : IperfLog.Mbps(v);
                g.Put(bx + trackW + 1, row, t.PadLeft(valW - 1), v == 0 ? Pal.Red : Pal.Text, Pal.PanelBg);
            }

            // ---- all results ----
            int listHead = chartTop + 2 * ServerBenchmark.FinalistCount + 1;
            int hostW = Math.Max(12, w - 4 - 4 - 27 - 9 - 9 - 9 - 28);
            g.Put(x + 2, listHead, Row("#", "Server", "Host", "Distance", "↓ Mbps", "↑ Mbps", "Note", hostW), Pal.Dim, Pal.PanelBg, bold: true);
            int listTop = listHead + 1, listRows = y + h - listTop;
            int selIdx = _selected == null ? -1 : results.IndexOf(_selected);
            if (selIdx >= 0 && selIdx < _scroll) _scroll = selIdx;
            if (selIdx >= _scroll + listRows) _scroll = selIdx - listRows + 1;
            _scroll = Math.Clamp(_scroll, 0, Math.Max(0, results.Count - listRows));
            for (int i = 0; i < listRows && _scroll + i < results.Count; i++)
            {
                var r = results[_scroll + i];
                bool sel = ReferenceEquals(r, _selected);
                string line = Row(r.RankText, r.Name, r.Host, r.PingText, r.DownText, r.UpText, r.Note, hostW);
                g.Put(x + 1, listTop + i, sel ? "▸" : " ", Pal.Accent, Pal.PanelBg);
                g.Put(x + 2, listTop + i, line.PadRight(w - 4), sel ? Pal.Head : r.Tested ? Pal.Text : Pal.Muted, sel ? Pal.TabBg : Pal.PanelBg, sel);
            }
        }

        static string Row(string rank, string name, string host, string ping, string down, string up, string note, int hostW) =>
            $"{Fit(rank, 3),3} {Fit(name, 26),-26} {Fit(host, hostW).PadRight(hostW)} {Fit(ping, 8),8} {Fit(down, 8),8} {Fit(up, 8),8}  {Fit(note, 26)}";
    }

    static string Fit(string s, int n) => s.Length <= n ? s : s[..Math.Max(0, n - 1)] + "…";
}
