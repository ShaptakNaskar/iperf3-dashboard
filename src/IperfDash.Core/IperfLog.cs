using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace IperfDash;

public enum RunState { NoFile, Waiting, Connecting, Warmup, Running, Finished, Interrupted, Error }

public enum StatusKind { Idle, Live, Warming, Stalled, Ended, Finished, Stopped, Error }

public readonly record struct Sample(double T, double Mbps);

public readonly record struct Bucket(double T0, double T1, double Avg, double Min, double Max);

/// <summary>
/// Incrementally tails an iperf3 text log (written with --logfile) and keeps per-second totals.
/// A background thread calls <see cref="Poll"/>; readers take <see cref="Sync"/> before reading state.
/// </summary>
public sealed partial class IperfLog
{
    [GeneratedRegex(@"^\[\s*(SUM|\d+)\]\s+([\d.]+)-([\d.]+)\s+sec\s+([\d.]+)\s+([KMGT]?)Bytes\s+([\d.]+)\s+([KMGT]?)bits/sec\s*(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex RowRx();

    [GeneratedRegex(@"^Connecting to host (\S+), port (\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ConnRx();

    readonly List<Sample> _samples = new();
    readonly List<Bucket> _buckets = new();
    double _bucketSize = -1;
    int _bucketUpto, _lastBucketStart;
    long _pos;
    string _partial = "";
    int _gen;
    bool _firstPoll = true, _sawSum, _clockLive;
    int _newSamples;

    /// <param name="path">Log to tail; empty means "nothing yet" (see <see cref="SetPath"/>).</param>
    public IperfLog(string path)
    {
        Path = path;
    }

    public object Sync { get; } = new();

    // Everything below is read under Sync.
    public string Path { get; private set; }
    public IReadOnlyList<Sample> Samples => _samples;
    public int Version { get; private set; }
    public RunState State { get; private set; } = RunState.NoFile;
    public string Host { get; private set; } = "";
    public int Port { get; private set; }
    public int Streams { get; private set; }
    public bool Reverse { get; private set; }
    public string LastError { get; private set; } = "";
    public double FinalMbps { get; private set; } = -1;
    public double TotalBytes { get; private set; }
    /// <summary>Bytes in measured (non-warm-up) intervals, for the hourly rate.</summary>
    public double MeasuredBytes { get; private set; }
    public double GbPerHour => LastT > 0 ? MeasuredBytes / 1e9 / LastT * 3600 : 0;
    public double Min { get; private set; }
    public double MinT { get; private set; }
    public double Max { get; private set; }
    public double MaxT { get; private set; }
    public bool Loading { get; private set; }
    public long FileBytes { get; private set; }
    public DateTime LastGrowthUtc { get; private set; } = DateTime.MinValue;
    /// <summary>Stopwatch timestamp of the newest sample seen while tailing live (0 if none).</summary>
    public long LastSampleTicks { get; private set; }
    /// <summary>Estimated wall-clock time of the run's first second.</summary>
    public DateTime? StartClock { get; private set; }

    double _sum;
    public int Count => _samples.Count;
    public double LastT => _samples.Count > 0 ? _samples[^1].T : 0;
    public double LastMbps => _samples.Count > 0 ? _samples[^1].Mbps : 0;
    public double Mean => _samples.Count > 0 ? _sum / _samples.Count : 0;

    public double SecondsSinceLastSample =>
        LastSampleTicks == 0 ? double.MaxValue : Stopwatch.GetElapsedTime(LastSampleTicks).TotalSeconds;

    /// <summary>A test is running and new samples are arriving right now (call under <see cref="Sync"/>).</summary>
    public bool IsStreaming =>
        State == RunState.Running && LastSampleTicks != 0 && (DateTime.UtcNow - LastGrowthUtc).TotalSeconds < 5;

    /// <summary>
    /// Where a live chart's line should end right now (call under <see cref="Sync"/>). iperf3 reports once a
    /// second; instead of jumping a whole second when each report lands, the tip glides from the previous sample
    /// to the newest one at real-time speed. That keeps the line and the scrolling axis moving smoothly, at the
    /// cost of showing the newest second up to one second late. Equals <see cref="LastT"/> when not streaming.
    /// </summary>
    public double PlayheadT
    {
        get
        {
            int n = _samples.Count;
            if (n < 2 || !IsStreaming) return LastT;
            return Math.Min(LastT, _samples[n - 2].T + SecondsSinceLastSample);
        }
    }

    public double MeanLast(double seconds)
    {
        int n = _samples.Count;
        if (n == 0) return 0;
        double cut = _samples[^1].T - seconds, s = 0;
        int k = 0;
        for (int i = n - 1; i >= 0 && _samples[i].T > cut; i--) { s += _samples[i].Mbps; k++; }
        return k > 0 ? s / k : 0;
    }

    /// <summary>Number of measured seconds slower than <paramref name="mbps"/>.</summary>
    public int CountBelow(double mbps)
    {
        int n = 0;
        foreach (var s in _samples) if (s.Mbps < mbps) n++;
        return n;
    }

    /// <summary>Index of the first sample with T &gt;= t.</summary>
    public int LowerBound(double t)
    {
        int lo = 0, hi = _samples.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_samples[mid].T < t) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /// <summary>Time-aligned buckets of <paramref name="size"/> seconds, cached and extended incrementally.</summary>
    public IReadOnlyList<Bucket> Buckets(double size)
    {
        if (size != _bucketSize || _bucketUpto > _samples.Count)
        {
            _buckets.Clear();
            _bucketUpto = 0;
            _lastBucketStart = 0;
            _bucketSize = size;
        }
        if (_bucketUpto == _samples.Count) return _buckets;

        int i = _bucketUpto;
        if (_buckets.Count > 0)
        {
            _buckets.RemoveAt(_buckets.Count - 1); // the last bucket may have been partial
            i = _lastBucketStart;
        }
        while (i < _samples.Count)
        {
            double lo = Math.Floor((_samples[i].T - 1e-6) / size) * size, hi = lo + size;
            int start = i;
            double sum = 0, mn = double.MaxValue, mx = double.MinValue;
            while (i < _samples.Count && _samples[i].T - 1e-6 < hi)
            {
                double v = _samples[i].Mbps;
                sum += v;
                if (v < mn) mn = v;
                if (v > mx) mx = v;
                i++;
            }
            _lastBucketStart = start;
            _buckets.Add(new Bucket(lo, hi, sum / (i - start), mn, mx));
        }
        _bucketUpto = _samples.Count;
        return _buckets;
    }

    public void SetPath(string path)
    {
        lock (Sync)
        {
            Path = path;
            _gen++;
            _pos = 0;
            _partial = "";
            _firstPoll = true;
            ResetRun();
            State = RunState.NoFile;
            Version++;
        }
    }

    /// <summary>Reads whatever was appended since the last call. Safe to call from a background thread.</summary>
    public void Poll()
    {
        string path;
        int gen;
        lock (Sync) { path = Path; gen = _gen; }

        var fi = string.IsNullOrWhiteSpace(path) ? null : new FileInfo(path);
        if (fi is not { Exists: true })
        {
            lock (Sync)
            {
                if (gen == _gen && State != RunState.NoFile) { State = RunState.NoFile; Version++; }
            }
            return;
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        long len = fs.Length;
        long pos;
        bool initial;
        lock (Sync)
        {
            if (gen != _gen) return;
            if (State == RunState.NoFile) { State = RunState.Waiting; Version++; }
            if (len < _pos)
            {
                // File was truncated or replaced: start over.
                _pos = 0;
                _partial = "";
                _firstPoll = true;
                ResetRun();
                State = RunState.Waiting;
                Version++;
            }
            FileBytes = len;
            pos = _pos;
            initial = _firstPoll;
            _newSamples = 0;
            if (initial && len > pos) { Loading = true; Version++; }
        }

        if (len > pos)
        {
            fs.Seek(pos, SeekOrigin.Begin);
            var buf = new byte[1 << 20];
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
            {
                string chunk = Encoding.ASCII.GetString(buf, 0, n);
                lock (Sync)
                {
                    if (gen != _gen) return;
                    _pos += n;
                    string s = _partial + chunk;
                    int last = s.LastIndexOf('\n');
                    if (last < 0) { _partial = s; continue; }
                    _partial = s[(last + 1)..];
                    foreach (var line in s.AsSpan(0, last).EnumerateLines())
                        ProcessLine(line.ToString());
                    if (initial) Version++;
                }
            }
        }

        lock (Sync)
        {
            if (gen != _gen) return;
            if (initial)
            {
                _firstPoll = false;
                Loading = false;
                fi.Refresh();
                LastGrowthUtc = fi.LastWriteTimeUtc;
                if (_samples.Count > 0) StartClock = fi.LastWriteTime - TimeSpan.FromSeconds(LastT);
                Version++;
            }
            else if (len > pos)
            {
                LastGrowthUtc = DateTime.UtcNow;
                if (_newSamples > 0)
                {
                    LastSampleTicks = Stopwatch.GetTimestamp();
                    if (!_clockLive)
                    {
                        StartClock = DateTime.Now - TimeSpan.FromSeconds(LastT);
                        _clockLive = true;
                    }
                }
                Version++;
            }
        }
    }

    void ResetRun()
    {
        _samples.Clear();
        _bucketSize = -1;
        _buckets.Clear();
        _bucketUpto = 0;
        _sum = 0;
        TotalBytes = 0;
        MeasuredBytes = 0;
        Min = double.MaxValue;
        MinT = 0;
        Max = 0;
        MaxT = 0;
        Streams = 0;
        Reverse = false;
        _sawSum = false;
        FinalMbps = -1;
        LastError = "";
        Host = "";
        Port = 0;
        LastSampleTicks = 0;
        StartClock = null;
        _clockLive = false;
    }

    void ProcessLine(string l)
    {
        if (l.StartsWith("Connecting to host", StringComparison.Ordinal))
        {
            ResetRun();
            State = RunState.Connecting;
            var c = ConnRx().Match(l);
            if (c.Success)
            {
                Host = c.Groups[1].Value;
                Port = int.Parse(c.Groups[2].Value, CultureInfo.InvariantCulture);
            }
            return;
        }
        if (l.StartsWith("Reverse mode", StringComparison.Ordinal)) { Reverse = true; return; }
        if (l.Contains(" connected to ", StringComparison.Ordinal)) { Streams++; return; }
        if (l.StartsWith("iperf3: error", StringComparison.Ordinal))
        {
            State = RunState.Error;
            LastError = l["iperf3: error".Length..].TrimStart(' ', '-');
            return;
        }
        if (l.StartsWith("iperf3: interrupt", StringComparison.Ordinal)) { State = RunState.Interrupted; return; }
        if (l.StartsWith("iperf Done", StringComparison.Ordinal)) { State = RunState.Finished; return; }

        var m = RowRx().Match(l);
        if (!m.Success) return;

        bool isSum = m.Groups[1].ValueSpan.SequenceEqual("SUM");
        if (isSum) _sawSum = true;
        else if (_sawSum || Streams > 1) return; // per-stream row; the [SUM] row carries the total

        double mbps = Num(m.Groups[6].Value) * BitScale(m.Groups[7].Value);
        double bytes = Num(m.Groups[4].Value) * ByteScale(m.Groups[5].Value);
        string rest = m.Groups[8].Value;

        if (rest.Contains("sender", StringComparison.Ordinal)) return;
        if (rest.Contains("receiver", StringComparison.Ordinal)) { FinalMbps = mbps; return; }

        TotalBytes += bytes;
        if (rest.Contains("omitted", StringComparison.Ordinal))
        {
            if (State == RunState.Connecting) State = RunState.Warmup;
            return;
        }

        MeasuredBytes += bytes;
        double t = Num(m.Groups[3].Value);
        _samples.Add(new Sample(t, mbps));
        _newSamples++;
        _sum += mbps;
        if (mbps < Min) { Min = mbps; MinT = t; }
        if (mbps > Max) { Max = mbps; MaxT = t; }
        State = RunState.Running;
    }

    static double Num(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

    static double BitScale(string p) => p switch
    {
        "K" => 1e-3, "M" => 1, "G" => 1e3, "T" => 1e6, _ => 1e-6,
    };

    static double ByteScale(string p) => p switch
    {
        "K" => 1024d, "M" => 1024d * 1024, "G" => 1024d * 1024 * 1024, "T" => 1024d * 1024 * 1024 * 1024, _ => 1,
    };

    // ---- shared helpers -------------------------------------------------------------------

    /// <summary>Status for display; call under Sync.</summary>
    public (StatusKind Kind, string Text) Describe(bool iperfRunning)
    {
        double quiet = (DateTime.UtcNow - LastGrowthUtc).TotalSeconds;
        switch (State)
        {
            case RunState.NoFile: return (StatusKind.Idle, string.IsNullOrWhiteSpace(Path) ? "Ready" : "Waiting for log file");
            case RunState.Waiting: return iperfRunning ? (StatusKind.Idle, "Starting") : (StatusKind.Idle, "Waiting for test");
            case RunState.Error: return (StatusKind.Error, "Error");
            case RunState.Finished: return (StatusKind.Finished, "Finished");
            case RunState.Interrupted: return (StatusKind.Stopped, "Stopped (Ctrl+C)");
        }
        if (Loading) return (StatusKind.Idle, "Loading");
        if (quiet > 5)
            return iperfRunning
                ? (StatusKind.Stalled, $"No data for {quiet:0}s")
                : (StatusKind.Ended, "Ended - iperf3 not running");
        return State switch
        {
            RunState.Connecting => (StatusKind.Warming, "Connecting"),
            RunState.Warmup => (StatusKind.Warming, "Warming up"),
            _ => (StatusKind.Live, "Live"),
        };
    }

    public static bool IsIperfRunning()
    {
        var ps = Process.GetProcessesByName("iperf3");
        foreach (var p in ps) p.Dispose();
        return ps.Length > 0;
    }

    public static string Elapsed(double seconds)
    {
        if (seconds < 0) seconds = 0;
        long s = (long)Math.Floor(seconds);
        return s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }

    public static string Mbps(double v) => v < 10 ? v.ToString("0.0") : v.ToString("N0");

    public static readonly double[] TimeSteps =
        { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200, 86400 };

    public static readonly double[] ValueSteps =
        { 5, 10, 20, 25, 50, 100, 200, 250, 500, 1000, 2000, 2500, 5000, 10000 };

    public static readonly double[] BucketSizes =
        { 2, 3, 5, 10, 15, 20, 30, 60, 120, 180, 300, 600, 900, 1800 };

    public static (double Top, double Step) NiceScale(double max, int maxTicks)
    {
        if (max <= 0) max = 1;
        double step = ValueSteps[^1];
        foreach (var s in ValueSteps)
            if (Math.Ceiling(max / s) <= maxTicks) { step = s; break; }
        return (Math.Ceiling(max / step) * step, step);
    }
}
