# iperf3 Dashboard

A live dashboard for [iperf3](https://github.com/esnet/iperf) speed tests on Windows and Linux: a smooth desktop
app (`iperf-dash`) and a matching terminal app (`iperf-tui`). Pick a server, press **Start**, and watch your
throughput in Mbps and MB/s, second by second, for 30 seconds or 24 hours.

![Dashboard showing a 24-hour test](docs/dashboard.png)
<sub>Screenshot uses generated demo data.</sub>

## Features

- **Runs the test for you.** No command line: choose server, streams, duration and direction, press Start / Stop.
- **Live, flicker-free chart.** GPU-drawn, scrolls with the display refresh; 1 min → 24 h views with min/max bands,
  hover for exact values. Mbps on the left axis, MB/s on the right. iperf3 reports once a second; the line glides
  smoothly between reports, so its tip trails the live numbers by up to a second.
- **Stats that matter for "is my line OK?"**: current, average, last 60 s, lowest/highest (with time), data
  transferred and GB/hour, and how often speed fell below your plan.
- **Server chooser** built on the public list at [iperf3serverlist.net](https://iperf3serverlist.net): search,
  measure distance (ping) to find nearby servers, or enter your own host and ports.
- **Benchmark servers** to find the fastest ones for *your* connection: a short download and upload test on each
  candidate, then a longer second round on the best five, shown as a bar chart to pick from.
- **Busy ports are skipped automatically** (public servers accept one test per port).
- **Clean stop.** Stopping behaves like Ctrl+C, so iperf3 prints its summary and the server frees the port at once.
- **Every run is saved** as a plain iperf3 text log; open any old run to view it again.
- **Nothing assumed.** No default server, no default plan: everything is a setting (see below).
- **Terminal version** with the same features, a braille chart and diff-based redraws (no flicker).

## Download

Get the latest zip from [Releases](https://github.com/ShaptakNaskar/iperf3-dashboard/releases):

| File | Use when |
| --- | --- |
| `iperf3-dashboard-<version>-win-x64.zip` | You just want it to work (self-contained, no .NET install needed). |
| `iperf3-dashboard-<version>-win-x64-framework-dependent.zip` | You have the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (or newer) and want a tiny download. |
| `iperf3-dashboard-<version>-linux-x64.tar.gz` | Linux: both apps (self-contained, no .NET install needed). |

Unzip anywhere and run `iperf-dash.exe` (or `iperf-tui.exe` in a terminal). `SHA256SUMS.txt` lists the checksums.

Requires Windows 10 or 11 (x64).

### Linux

Unpack and run either app:

```
tar xzf iperf3-dashboard-<version>-linux-x64.tar.gz
./iperf-dash      # desktop app
./iperf-tui       # terminal app
```

Install iperf3 from your package manager first (`apt install iperf3`, `dnf install iperf3`, `pacman -S iperf3`…);
the app finds it on your `PATH`. The **Download iperf3** feature is Windows-only. Everything else works the same,
including the clean stop. Settings and logs live in `~/.local/share/IperfDash` (or `$XDG_DATA_HOME/IperfDash`).

### iperf3 itself

iperf3 is **not bundled**. On start the app looks for `iperf3.exe` (`iperf3` on Linux), in this order:

1. the path set in **Settings**,
2. next to the app (or up to three folders above it),
3. a copy previously downloaded by the app,
4. your `PATH`.

If none is found, the app offers **Download iperf3**. It fetches the latest Windows build from
[ar51an/iperf3-win-builds](https://github.com/ar51an/iperf3-win-builds) (configurable), checks the file's SHA-256
against the checksum GitHub publishes for the release asset, and unpacks it into the app's data folder. You can also
point it at any `iperf3.exe` you already have.

## Using it

1. **Choose a server.** Click the server box. Search the list (e.g. `asia`, `SG`, `london`), press **Measure
   distance** to sort by ping, then **Use this server**. Nearby servers are usually steadier, but try a few: the
   closest isn't always the fastest. You can also type any host and ports (e.g. `5201-5210`).
   Or let the app find the fastest one for you: see **Benchmark servers** below.
2. **Set your plan** (optional) in **Settings** to get the plan line, "% of plan" and below-plan counts.
3. Pick **streams** (4 is a good start), **duration** (`30s`, `5m`, `1h30m`, `24h`…) and **Download/Upload**.
4. Press **Start test** (F5). Press **Stop test** any time.

Keyboard: `F5` start/stop, `1`–`6` chart range, `Ctrl+O` open a log, `Ctrl+,` settings.

### Benchmark servers

In the server chooser, press **Benchmark servers…**. It tests the servers currently shown, so search first (e.g.
`europe`) to narrow it down.

1. Choose **Quick** (the 15 nearest servers that answer a ping, about 11 minutes) or **Extended** (every server
   shown that answers a ping; with the full public list that can take an hour or more).
2. Choose what **best** means: **↓↑ Both** (average of download and upload), **↓ Download** or **↑ Upload**. You
   can switch this during or after a run; the ranking updates straight away.
3. Press **Start benchmark**. Each server gets a 10-second download and a 10-second upload test (round 1). The best
   five are then tested again for 20 seconds each way (round 2). A server's final speed is both rounds averaged,
   weighted by test length.
4. The chart shows the top five, with a download and an upload bar each; the table below lists every server tested,
   with any errors (busy, refused…). Click a bar or a row, then **Use this server**.

Tests run one at a time, use your streams setting, and skip busy ports as usual. Stop any time: the results so far
stay on screen. A benchmark moves a lot of data (round 1 alone is 20 seconds at full speed per server), so mind your
data cap, and remember the public servers are shared.

> **Data use:** a test downloads (or uploads) as fast as your line allows: about **100 GB per hour on a 250 Mbps
> line**. Long tests also slow down everything else on your network while they run. Check your data cap first.

### Terminal app

```
iperf-tui                       # dashboard + test runner
iperf-tui --server HOST --ports 5201-5210 --duration 5m --start
iperf-tui path\to\log.txt       # just watch a log
iperf-tui --help
```

Keys: `s` start/stop · `p` choose server (type to filter, `F2` measure distance, `F3` benchmark, `Tab` custom host) ·
`t` duration · `n` streams · `d` download/upload · `l` plan speed · `i` download iperf3 · `1`–`6` range · `q` quit.

In the benchmark: `Enter` (or `s`) start · `Tab` quick/extended · `r` rank by both/download/upload · `↑↓` select ·
`Enter` use the selected server · `Esc` back (stops a run first).

## Settings

Everything is configurable, in the **Settings** dialog or in `settings.json`:

| Setting | Meaning | Default |
| --- | --- | --- |
| `Server`, `Ports`, `Streams`, `DurationSec`, `Download` | The test. Ports may be a range or list; busy ones are skipped in order. | none, `5201`, `4`, `60`, download |
| `PlanMbps` | Your plan's speed; `0` hides all plan-based figures. | `0` |
| `LowPercent`, `DipPercent` | "Slow" and "dip" thresholds as % of plan. | `80`, `50` |
| `OmitSec` | Warm-up seconds left out of results (`iperf3 -O`). | `3` |
| `ExtraArgs` | Extra iperf3 arguments, e.g. `-4`, `-w 4M`, `-C bbr`. | empty |
| `IperfPath` | iperf3 program to use; empty = find automatically. | empty |
| `LogsFolder` | Where runs are saved. | `<data>\logs` |
| `ServerListUrl` | Public server list (JSON array). | `https://export.iperf3serverlist.net/listed_iperf3_servers.json` |
| `IperfReleaseRepo`, `IperfAssetPattern` | Where "Download iperf3" gets its build. | `ar51an/iperf3-win-builds`, `^iperf-[\d.]+-win64\.zip$` |

**Data folder** (settings, logs, server-list cache, downloaded iperf3):
`%IPERFDASH_DATA%` if set; otherwise the app's own folder if it contains a `settings.json` (**portable mode**:
create an empty `settings.json` next to the exe); otherwise `%LocalAppData%\IperfDash` on Windows and
`~/.local/share/IperfDash` on Linux.

Command-line options override saved settings for both apps: `--server`, `--ports`, `--streams`, `--duration`,
`--download`/`--upload`, `--plan`, `--omit`, `--iperf`, `--start`; the desktop app also takes `--range SECONDS`.

## How stopping works (and why it's not just "kill")

Windows builds of iperf3 are usually Cygwin programs. Killing one mid-test loses its summary and can leave the public
server thinking the test is still running, blocking that port for others. Cygwin also ignores the standard Windows
Ctrl+C signal for programs without a terminal. So the app runs iperf3 in its own hidden console and *types* Ctrl+C
into it, exactly as if you'd pressed it. iperf3 then shuts down properly. (If that ever fails, it falls back to
closing the console, then to terminating the process.) If the dashboard itself crashes, a Windows job object ends
iperf3 too, so no test is left running unattended.

On Linux none of this is needed: Stop sends iperf3 SIGINT (what Ctrl+C sends), then SIGTERM if it doesn't exit.
If the app is closed or terminated (SIGTERM, SIGHUP), it stops iperf3 the same way. A hard kill
(`kill -9`) can't be caught, so in that case iperf3 keeps running until its duration ends.

## Building from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```
git clone https://github.com/ShaptakNaskar/iperf3-dashboard
cd iperf3-dashboard
dotnet build IperfDash.slnx -c Release
```

This builds everything on either Windows or Linux. The desktop app exists twice, as the same app in two UI
toolkits: WPF for Windows and [Avalonia](https://avaloniaui.net) for Linux. The WPF project also compiles on
Linux (it just doesn't run there), so one build checks everything. If you're adding a feature, read
[AGENTS.md](AGENTS.md) first: changes go into both desktop apps together.

| Project | What |
| --- | --- |
| `src/IperfDash.Core` | Log parser, settings, server list, iperf3 finder/installer, test runner, clean-stop logic |
| `src/IperfDash.Gui.Windows` | Desktop app for Windows, WPF (`iperf-dash.exe`) |
| `src/IperfDash.Gui.Linux` | Desktop app for Linux, Avalonia (`iperf-dash`) |
| `src/IperfDash.Tui` | Terminal app (`iperf-tui.exe` / `iperf-tui`) |

Single-file publish, as CI does it:

```
dotnet publish src/IperfDash.Gui.Windows -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o out
dotnet publish src/IperfDash.Tui -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o out
dotnet publish src/IperfDash.Gui.Linux -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o out-linux
dotnet publish src/IperfDash.Tui -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o out-linux
```

Pushing a tag like `v0.2.0` builds the Windows zips and the Linux tarball and publishes a GitHub release.

Handy for screenshots and tests: `iperf-dash --snapshot out.png [--delay ms] [--open servers|settings|benchmark]`
renders the window to a PNG and exits; `iperf-tui --once --width 110 --height 34` prints one frame as text. Both apps
take `--benchmark quick|extended` to open the benchmark and start it; with `--once` the terminal app runs it for
`--delay` ms, prints that frame and stops.

## Credits and licenses

- This project: [MIT](LICENSE).
- [iperf3](https://github.com/esnet/iperf) by ESnet / Lawrence Berkeley National Laboratory (BSD-3-Clause), not
  redistributed here.
- Windows iperf3 builds by [ar51an/iperf3-win-builds](https://github.com/ar51an/iperf3-win-builds) (Apache-2.0),
  downloaded on request from their releases. They include `cygwin1.dll` (LGPL-3.0); its source is available from
  [cygwin.com](https://cygwin.com).
- Linux desktop UI built with [Avalonia](https://github.com/AvaloniaUI/Avalonia) (MIT).
- Public server list by [iperf3serverlist.net](https://iperf3serverlist.net). Please be considerate with public
  servers: they're shared, and long tests occupy a port others could use.
