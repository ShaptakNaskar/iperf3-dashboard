using System.Diagnostics;

namespace IperfDash;

/// <summary>
/// Runs iperf3 as a client (on Windows in its own hidden console), writing a text log that <see cref="IperfLog"/> tails.
/// Moves on to the next port when a server port is busy, and stops tests like Ctrl+C (see <see cref="ConsoleControl"/>).
/// </summary>
public sealed class BenchmarkRunner
{
    Process? _proc;
    CancellationTokenSource? _stop;
    volatile string _message = "";

    public bool IsRunning { get; private set; }

    /// <summary>Latest progress text.</summary>
    public string Message => _message;

    /// <summary>Raised whenever <see cref="Message"/> changes (on an arbitrary thread).</summary>
    public event Action<string>? MessageChanged;

    public void Stop() => _stop?.Cancel();

    /// <summary>A fresh log path in the configured logs folder.</summary>
    public static string NewLogPath(AppSettings s)
    {
        Directory.CreateDirectory(s.EffectiveLogsFolder);
        return Path.Combine(s.EffectiveLogsFolder, $"run-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
    }

    public static string BuildArgs(AppSettings s, int port, string logPath)
    {
        var args = $"-c {s.Server} -p {port} {(s.Download ? "-R " : "")}-P {s.Streams} -t {s.DurationSec} ";
        if (s.OmitSec > 0) args += $"-O {s.OmitSec} ";
        args += $"--connect-timeout 5000 --forceflush --logfile \"{logPath}\"";
        if (!string.IsNullOrWhiteSpace(s.ExtraArgs)) args += " " + s.ExtraArgs.Trim();
        return args;
    }

    /// <summary>Runs one test (trying each configured port until one accepts). Returns when it ends.</summary>
    public async Task RunAsync(string iperfExe, AppSettings settings, string logPath, IperfLog log)
    {
        var s = settings.Clone();
        var ports = PortList.Parse(s.Ports) ?? [5201];
        IsRunning = true;
        _stop = new CancellationTokenSource();
        var stop = _stop.Token;
        try
        {
            ConsoleControl.AllowCtrlCInChildren();
            for (int i = 0; i < ports.Count; i++)
            {
                int port = ports[i];
                Say($"Connecting to {s.Server}:{port}…");
                _proc = Process.Start(StartInfo(iperfExe, BuildArgs(s, port, logPath)))!;
                if (!OperatingSystem.IsWindows())
                {
                    // Results go to the log file; anything else iperf3 prints must not land on the TUI's screen.
                    _proc.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 } d) ConsoleControl.Trace?.Invoke($"iperf3: {d}"); };
                    _proc.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } d) ConsoleControl.Trace?.Invoke($"iperf3: {d}"); };
                    _proc.BeginOutputReadLine();
                    _proc.BeginErrorReadLine();
                }
                ChildJob.Add(_proc);
                ConsoleControl.Trace?.Invoke($"started iperf3 pid {_proc.Id} on port {port}");

                bool streaming = false;
                while (!_proc.HasExited && !stop.IsCancellationRequested)
                {
                    lock (log.Sync) streaming = log.State is RunState.Warmup or RunState.Running;
                    if (streaming) break;
                    await Task.Delay(100);
                }
                if (stop.IsCancellationRequested) { await StopProcessAsync(); Say("Stopped"); return; }

                if (streaming)
                {
                    Say($"Running on port {port}");
                    while (!_proc.HasExited && !stop.IsCancellationRequested) await Task.Delay(200);
                    if (stop.IsCancellationRequested) { await StopProcessAsync(); Say("Stopped"); }
                    else Say(_proc.ExitCode == 0 ? "Test finished" : "Test ended with an error");
                    return;
                }

                // Exited before any data: usually "server busy" or a refused connection.
                await Task.Delay(300); // let the log poller pick up the error text
                string err;
                lock (log.Sync) err = Shorten(log.LastError);
                if (i == ports.Count - 1)
                {
                    Say(ports.Count == 1 ? $"Port {port}: {err}" : $"No free port ({err})");
                    return;
                }
                Say($"Port {port}: {err} – trying {ports[i + 1]}…");
                try { await Task.Delay(1200, stop); }
                catch (OperationCanceledException) { Say("Stopped"); return; }
            }
        }
        catch (Exception ex)
        {
            Say($"Could not run iperf3: {ex.Message}");
        }
        finally
        {
            _proc?.Dispose();
            _proc = null;
            IsRunning = false;
        }
    }

    static ProcessStartInfo StartInfo(string exe, string args) => OperatingSystem.IsWindows()
        // Own hidden console (not CreateNoWindow): Cygwin builds only honour Ctrl+C typed into a real console.
        ? new ProcessStartInfo(exe, args)
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        }
        : new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            RedirectStandardInput = true, // keep it off the terminal the TUI is reading keys from
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

    async Task StopProcessAsync()
    {
        if (_proc is not { HasExited: false } p) return;
        Say("Stopping…");
        await ConsoleControl.StopAsync(p);
    }

    void Say(string m)
    {
        _message = m;
        MessageChanged?.Invoke(m);
    }

    static string Shorten(string err)
    {
        if (err.Contains("busy", StringComparison.OrdinalIgnoreCase)) return "server busy";
        if (err.Contains("refused", StringComparison.OrdinalIgnoreCase)) return "connection refused";
        if (err.Contains("reset", StringComparison.OrdinalIgnoreCase)) return "connection reset";
        if (err.Contains("timed out", StringComparison.OrdinalIgnoreCase) || err.Contains("timeout", StringComparison.OrdinalIgnoreCase)) return "timed out";
        if (err.Contains("resolve", StringComparison.OrdinalIgnoreCase) || err.Contains("host", StringComparison.OrdinalIgnoreCase) && err.Contains("unknown", StringComparison.OrdinalIgnoreCase)) return "unknown host";
        return err.Length > 70 ? err[..70] + "…" : err.Length == 0 ? "no response" : err;
    }
}
