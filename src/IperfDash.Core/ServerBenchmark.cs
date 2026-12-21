namespace IperfDash;

/// <summary>How many servers a benchmark looks at.</summary>
public enum BenchmarkScope
{
    /// <summary>The <see cref="ServerBenchmark.QuickCount"/> nearest servers that answer a ping.</summary>
    Quick,
    /// <summary>Every server that answers a ping.</summary>
    Extended,
}

/// <summary>What "best" means when ranking benchmark results.</summary>
public enum BenchmarkRank { Combined, Download, Upload }

/// <summary>One server's results in a benchmark. Speeds are Mbps; -1 = not measured, 0 = failed.</summary>
public sealed class ServerScore
{
    public ServerScore(PublicServer server) => Server = server;

    public PublicServer Server { get; }
    public double Down1 { get; internal set; } = -1;
    public double Up1 { get; internal set; } = -1;
    public double Down2 { get; internal set; } = -1;
    public double Up2 { get; internal set; } = -1;
    /// <summary>Why a test failed (last failure), or "".</summary>
    public string Error { get; internal set; } = "";
    /// <summary>Made it into round 2.</summary>
    public bool Finalist { get; internal set; }
    /// <summary>Position in the current ranking (1 = best), 0 if not ranked.</summary>
    public int Rank { get; internal set; }

    /// <summary>Download speed over both rounds, weighted by test length (round 2 runs longer).</summary>
    public double Down => Combine(Down1, Down2);
    public double Up => Combine(Up1, Up2);

    public double Score(BenchmarkRank by) => by switch
    {
        BenchmarkRank.Download => Math.Max(0, Down),
        BenchmarkRank.Upload => Math.Max(0, Up),
        _ => (Math.Max(0, Down) + Math.Max(0, Up)) / 2,
    };

    public bool Tested => Down1 >= 0 || Up1 >= 0;
    public bool Worked => Down > 0 || Up > 0;

    // Display helpers (for grids).
    public string Name => Server.Label.Length > 0 ? Server.Label : Server.Host;
    public string Host => Server.Host;
    public string PingText => Server.LatencyText;
    public string DownText => Text(Down);
    public string UpText => Text(Up);
    public string RankText => Rank > 0 ? Rank.ToString() : "";
    public string Note => Finalist ? "finalist" + (Error.Length > 0 ? $" · {Error}" : "") : Error;

    static string Text(double v) => v < 0 ? "" : v == 0 ? "failed" : $"{IperfLog.Mbps(v)}";

    static double Combine(double r1, double r2)
    {
        if (r2 < 0) return r1;
        if (r1 < 0) return r2;
        return (r1 * ServerBenchmark.Round1Sec + r2 * ServerBenchmark.Round2Sec) / (ServerBenchmark.Round1Sec + ServerBenchmark.Round2Sec);
    }
}

/// <summary>
/// A frozen copy of a <see cref="ServerScore"/>'s display values, for grids: a new row per refresh makes the grid
/// redraw the cells (scores change in place, without change notifications).
/// </summary>
public sealed class ScoreRow
{
    public ScoreRow(ServerScore s)
    {
        Score = s;
        RankText = s.RankText;
        Name = s.Name;
        Host = s.Host;
        PingText = s.PingText;
        DownText = s.DownText;
        UpText = s.UpText;
        Note = s.Note;
    }

    public ServerScore Score { get; }
    public string RankText { get; }
    public string Name { get; }
    public string Host { get; }
    public string PingText { get; }
    public string DownText { get; }
    public string UpText { get; }
    public string Note { get; }
}

/// <summary>
/// Finds the fastest servers for this connection: pings the list, runs a short download and upload test on each
/// candidate (round 1), then tests the best <see cref="FinalistCount"/> again for longer (round 2).
/// Tests run one at a time, so only one public server port is busy at any moment.
/// </summary>
public sealed class ServerBenchmark
{
    public const int QuickCount = 15, FinalistCount = 5, Round1Sec = 10, Round2Sec = 20;

    readonly object _gate = new();
    readonly List<ServerScore> _scores = new();
    CancellationTokenSource? _stop;
    BenchmarkRunner? _runner;

    public bool IsRunning { get; private set; }
    /// <summary>Progress text, e.g. "Round 1 · 3/15 · Frankfurt · download…".</summary>
    public string Message { get; private set; } = "";
    /// <summary>0…1.</summary>
    public double Progress { get; private set; }
    public BenchmarkRank RankBy { get; private set; } = BenchmarkRank.Combined;

    /// <summary>Raised (on an arbitrary thread) whenever results or progress change.</summary>
    public event Action? Changed;

    /// <summary>A snapshot of the results, best first (untested servers last).</summary>
    public List<ServerScore> Results
    {
        get { lock (_gate) return _scores.ToList(); }
    }

    /// <summary>The ranked finalists, best first (empty until round 2 starts).</summary>
    public List<ServerScore> Finalists
    {
        get { lock (_gate) return _scores.Where(s => s.Finalist).ToList(); }
    }

    /// <summary>What a run over <paramref name="listed"/> servers will do, and roughly how long it takes.</summary>
    public static string Describe(BenchmarkScope scope, int listed)
    {
        int n = scope == BenchmarkScope.Quick ? Math.Min(QuickCount, listed) : listed;
        string time = Minutes(n) is var m && m >= 90 ? $"{m / 60.0:0.#} hours" : $"{m} min";
        return scope == BenchmarkScope.Quick
            ? $"Quick: the {n} nearest of {listed} servers, about {time}"
            : $"Extended: all {listed} servers (those that answer a ping), up to about {time}";
    }

    /// <summary>Rough length of a run over <paramref name="servers"/> candidates, in minutes.</summary>
    public static int Minutes(int servers)
    {
        const int overhead = 4; // connect, warm-up and stop per test
        int finalists = Math.Min(FinalistCount, servers);
        int sec = servers * 2 * (Round1Sec + overhead) + finalists * 2 * (Round2Sec + overhead);
        return Math.Max(1, (int)Math.Round(sec / 60.0));
    }

    public void Stop()
    {
        _stop?.Cancel();
        _runner?.Stop();
    }

    /// <summary>Re-ranks the results (e.g. after the user picks a different criterion).</summary>
    public void SetRank(BenchmarkRank by)
    {
        lock (_gate)
        {
            RankBy = by;
            Sort();
        }
        Changed?.Invoke();
    }

    /// <summary>Runs the whole benchmark. Returns when it ends or is stopped.</summary>
    public async Task RunAsync(string iperfExe, AppSettings settings, IEnumerable<PublicServer> servers,
        BenchmarkScope scope, BenchmarkRank rankBy, CancellationToken ct = default)
    {
        if (IsRunning) return;
        IsRunning = true;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stop = _stop.Token;
        RankBy = rankBy;
        lock (_gate) _scores.Clear();
        string tempDir = Path.Combine(Path.GetTempPath(), $"iperfdash-bench-{Environment.ProcessId}");
        try
        {
            // ---- shortlist by distance ----
            var all = servers.Where(s => s.Host.Length > 0).ToList();
            var unprobed = all.Where(s => s.LatencyMs == null).ToList();
            if (unprobed.Count > 0)
            {
                int done = 0;
                Say($"Measuring distance… 0/{unprobed.Count}", 0);
                await ServerList.ProbeAllAsync(unprobed, _ => Say($"Measuring distance… {Interlocked.Increment(ref done)}/{unprobed.Count}", 0), stop);
            }
            var candidates = all.Where(s => s.LatencyMs > 0).OrderBy(s => s.LatencyMs).ToList();
            if (scope == BenchmarkScope.Quick) candidates = candidates.Take(QuickCount).ToList();
            if (candidates.Count == 0) { Say("No server answered a ping – nothing to test", 0); return; }
            lock (_gate) _scores.AddRange(candidates.Select(s => new ServerScore(s)));
            Directory.CreateDirectory(tempDir);

            int finalists = Math.Min(FinalistCount, candidates.Count);
            int totalTests = 2 * candidates.Count + 2 * finalists, testNo = 0;

            // ---- round 1 ----
            List<ServerScore> round1;
            lock (_gate) round1 = _scores.ToList();
            for (int i = 0; i < round1.Count; i++)
            {
                var sc = round1[i];
                string where = $"Round 1 · {i + 1}/{round1.Count} · {sc.Name}";
                sc.Down1 = await TestAsync(iperfExe, settings, sc, true, Round1Sec, $"{where} · download", testNo++ / (double)totalTests, tempDir, stop);
                Resort();
                sc.Up1 = await TestAsync(iperfExe, settings, sc, false, Round1Sec, $"{where} · upload", testNo++ / (double)totalTests, tempDir, stop);
                Resort();
            }

            // ---- round 2: the best few again, for longer ----
            List<ServerScore> round2;
            lock (_gate)
            {
                round2 = _scores.Where(s => s.Worked).Take(FinalistCount).ToList();
                foreach (var s in round2) s.Finalist = true;
            }
            totalTests = testNo + 2 * round2.Count;
            Changed?.Invoke();
            for (int i = 0; i < round2.Count; i++)
            {
                var sc = round2[i];
                string where = $"Round 2 · {i + 1}/{round2.Count} · {sc.Name}";
                sc.Down2 = await TestAsync(iperfExe, settings, sc, true, Round2Sec, $"{where} · download", testNo++ / (double)totalTests, tempDir, stop);
                Resort();
                sc.Up2 = await TestAsync(iperfExe, settings, sc, false, Round2Sec, $"{where} · upload", testNo++ / (double)totalTests, tempDir, stop);
                Resort();
            }

            var best = Results.FirstOrDefault(s => s.Worked);
            Say(best == null
                ? "Done – no server completed a test"
                : $"Done – fastest: {best.Name} ({Summary(best)})", 1);
        }
        catch (OperationCanceledException)
        {
            Say("Stopped – results so far are shown", Progress);
        }
        catch (Exception ex)
        {
            Say($"Benchmark failed: {ex.Message}", Progress);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch (Exception) { /* temp logs: leave them if locked */ }
            _runner = null;
            IsRunning = false;
            Changed?.Invoke();
        }
    }

    /// <summary>"↓ 512 · ↑ 48 Mbps"</summary>
    public static string Summary(ServerScore s) => $"↓ {Show(s.Down)} · ↑ {Show(s.Up)} Mbps";

    static string Show(double v) => v < 0 ? "–" : v == 0 ? "failed" : IperfLog.Mbps(v);

    /// <summary>One test in one direction; returns Mbps, or 0 if it failed.</summary>
    async Task<double> TestAsync(string iperfExe, AppSettings settings, ServerScore sc, bool download, int seconds,
        string what, double progress, string tempDir, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Say(what + "…", progress);
        var s = settings.Clone();
        s.Server = sc.Server.Host;
        s.Ports = sc.Server.Ports;
        s.Download = download;
        s.DurationSec = seconds;
        s.OmitSec = Math.Min(settings.OmitSec, 2);

        string logPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}.txt");
        var log = new IperfLog(logPath);
        var runner = new BenchmarkRunner();
        _runner = runner;
        using var polling = new CancellationTokenSource();
        var poller = Task.Run(async () =>
        {
            while (!polling.IsCancellationRequested)
            {
                try { log.Poll(); } catch (Exception) { /* retry next tick */ }
                try { await Task.Delay(100, polling.Token); } catch (OperationCanceledException) { }
            }
        });
        runner.MessageChanged += m => Say($"{what} · {m}", progress);
        await runner.RunAsync(iperfExe, s, logPath, log);
        polling.Cancel();
        await poller;
        try { log.Poll(); } catch (Exception) { }
        stop.ThrowIfCancellationRequested();

        lock (log.Sync)
        {
            if (log.State == RunState.Finished && log.Count > 0)
                return log.FinalMbps > 0 ? log.FinalMbps : log.Mean;
            if (log.Count > 0) return log.Mean; // ended early, but measured something
            sc.Error = $"{(download ? "download" : "upload")}: {Shorten(runner.Message, log.LastError)}";
            return 0;
        }
    }

    static string Shorten(string runnerMessage, string logError)
    {
        string m = runnerMessage.StartsWith("Port ", StringComparison.Ordinal) && runnerMessage.Contains(':')
            ? runnerMessage[(runnerMessage.IndexOf(':') + 1)..].Trim()
            : runnerMessage.StartsWith("No free port", StringComparison.Ordinal) ? "all ports busy"
            : logError;
        return m.Length == 0 ? "no result" : m.Length > 40 ? m[..40] + "…" : m;
    }

    void Resort()
    {
        lock (_gate) Sort();
        Changed?.Invoke();
    }

    /// <summary>Best score first; untested servers last, nearest first. Call under _gate.</summary>
    void Sort()
    {
        var by = RankBy;
        var ordered = _scores
            .OrderByDescending(s => s.Tested)
            .ThenByDescending(s => s.Score(by))
            .ThenBy(s => s.Server.LatencySort)
            .ToList();
        _scores.Clear();
        _scores.AddRange(ordered);
        int rank = 0;
        foreach (var s in _scores) s.Rank = s.Worked ? ++rank : 0;
    }

    void Say(string message, double progress)
    {
        Message = message;
        Progress = progress;
        Changed?.Invoke();
    }
}
