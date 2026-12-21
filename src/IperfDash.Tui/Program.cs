using System.Text;
using IperfDash;

if (args.Length == 2 && args[0] == ConsoleControl.HelperFlag)
    return ConsoleControl.HelperMain(args[1]);

var (path, opts) = Cli.Parse(args);
if (opts.ContainsKey("help"))
{
    Console.WriteLine(Help.Text);
    return 0;
}

var settings = AppSettings.Load();
settings.ApplyOverrides(opts);
var log = new IperfLog(path ?? Cli.NewestLog(settings) ?? "");
var app = new TuiApp(log, settings, opts);

if (opts.TryGetValue("trace", out var tracePath))
    ConsoleControl.Trace = m => File.AppendAllText(tracePath, $"{DateTime.Now:HH:mm:ss.fff} {m}{Environment.NewLine}");

if (opts.ContainsKey("once"))
{
    // Test/doc aid: render a single frame as plain text (works with redirected output).
    log.Poll();
    if (opts.TryGetValue("benchmark", out var scope))
    {
        // With --benchmark: run it for --delay ms, print that frame, then stop it cleanly.
        app.Benchmark(scope).Wait();
        Thread.Sleep(opts.TryGetValue("delay", out var d) ? int.Parse(d) : 2500);
    }
    int w = opts.TryGetValue("width", out var ws) ? int.Parse(ws) : 110;
    int h = opts.TryGetValue("height", out var hs) ? int.Parse(hs) : 34;
    using var stdout = Console.OpenStandardOutput();
    stdout.Write(Encoding.UTF8.GetBytes(app.Render(w, h).ToPlain()));
    app.StopBenchmark();
    return 0;
}

return app.Run();

static class Help
{
    public const string Text = """
        iperf-tui - live iperf3 dashboard for the terminal

        Usage: iperf-tui [log.txt] [options]

          log.txt            Watch this iperf3 log (default: newest run in the logs folder)

        Test options (saved as your defaults, shared with iperf-dash):
          --server HOST      iperf3 server to test against
          --ports LIST       5201, 5201-5210 or 5201,5203 (busy ports are skipped in order)
          --streams N        parallel connections (iperf3 -P)
          --duration D       90, 45s, 5m, 1h30m, 24h
          --download         server sends to you (iperf3 -R)
          --upload           you send to the server
          --plan MBPS        your plan's speed, for the plan line and percentages (0 = none)
          --omit N           warm-up seconds left out of results (iperf3 -O)
          --iperf PATH       iperf3 program to use
          --start            start a test immediately
          --benchmark SCOPE  open the server benchmark and start it (quick or extended)

        Keys: s start/stop   p choose server   t duration   n streams   d download/upload
              l plan speed   i download iperf3 (Windows)   1-6 chart range   q quit
              In the server list: F2 measure distance   F3 benchmark servers

        Everything else (thresholds, logs folder, server list URL, extra iperf3 args) lives in
        settings.json; see the README or use the Settings dialog in iperf-dash.
        """;
}
