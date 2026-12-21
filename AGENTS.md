# Working on iperf3 Dashboard

Instructions for anyone changing this repo, human or AI agent. Read this before adding a feature.

## Layout

| Folder | What | Runs on |
| --- | --- | --- |
| `src/IperfDash.Core` | Everything that isn't UI: log parsing and stats (`IperfLog`), settings (`AppSettings`), test runner, iperf3 finder/installer, server list, clean stop (`ConsoleControl`) | both |
| `src/IperfDash.Gui.Windows` | Desktop app, WPF | Windows |
| `src/IperfDash.Gui.Linux` | Desktop app, Avalonia | Linux |
| `src/IperfDash.Tui` | Terminal app, one codebase | both |

The two desktop apps are **the same app written twice**: same layout, colours, wording, keys, options and
behaviour. Only the UI toolkit differs.

## The rules

1. **Logic goes in Core.** Parsing, stats, settings, validation, anything about running iperf3: write it once in
   `IperfDash.Core` and call it from the UIs. Don't put logic in a UI project that another UI would need too.
2. **Every desktop change lands in both desktop apps, in the same commit.** A new button, setting, dialog field,
   stat, chart behaviour, keyboard shortcut or command-line option goes into `Gui.Windows` *and* `Gui.Linux`.
   Never leave one behind "for later".
3. **The terminal app gets the feature too** whenever it makes sense in a terminal (a setting, a stat, a key).
   If it doesn't, say why in the commit message.
4. **Platform differences go behind `OperatingSystem.IsWindows()`** (or similar) in Core, not in copies of code.
5. **Settings are shared.** All three apps read and write the same `settings.json` through `AppSettings`. A new
   setting is a property there, with its validation, plus a field in both Settings dialogs.
6. **Nothing is assumed about the user's line**: no default server, no default plan speed.
7. **Update `README.md`** when something users see or configure changes (features, keys, settings table, options).

## Where things live in each desktop app

| Piece | `Gui.Windows` (WPF) | `Gui.Linux` (Avalonia) |
| --- | --- | --- |
| Startup, command line | `App.xaml.cs` | `App.axaml.cs` (`Program.Main`) |
| Theme, shared styles | `Theme.xaml` (keyed styles: `Style="{StaticResource Card}"`) | `App.axaml` (style classes: `Classes="card"`) |
| Main window | `MainWindow.xaml(.cs)` | `MainWindow.axaml(.cs)` |
| Chart | `ChartView.cs` (WPF `DrawingContext`) | `ChartView.cs` (Avalonia `DrawingContext`) |
| Server picker | `ServerPickerWindow.xaml(.cs)` | `ServerPickerWindow.axaml(.cs)` |
| Settings | `SettingsWindow.xaml(.cs)` | `SettingsWindow.axaml(.cs)` |
| Server benchmark | `BenchmarkWindow.xaml(.cs)`, `BenchChartView.cs` | `BenchmarkWindow.axaml(.cs)`, `BenchChartView.cs` |
| Message box | `MessageBox.Show` | `ConfirmDialog.cs` |

The code-behind files are deliberately kept parallel (same methods in the same order; Avalonia versions of methods
that open dialogs end in `Async`, e.g. `ChooseServer` ↔ `ChooseServerAsync`), so a change in one shows
you exactly where it goes in the other. Keep it that way.

Common translations: `Visibility` → `IsVisible`; `ToolTip="…"` → `ToolTip.Tip="…"`; `Loaded` → `Opened`;
`DialogResult = true` → `Close(true)` with `ShowDialog<bool>`; `Microsoft.Win32.OpenFileDialog` →
`StorageProvider.OpenFilePickerAsync`; `CompositionTarget.Rendering` → `RequestAnimationFrame`;
`Dispatcher.BeginInvoke` → `Dispatcher.UIThread.Post`.

## Build and check

```
dotnet build IperfDash.slnx -c Release
```

This builds all four projects on **either** OS (the WPF project sets `EnableWindowsTargeting`, so it compiles
on Linux even though it only runs on Windows). It must pass with no errors before you commit. CI builds the
solution on both Windows and Linux, then publishes the Windows apps (WPF + terminal) and the Linux apps
(Avalonia + terminal).

Testing aids, all apps:

- `IPERFDASH_DATA=/some/temp/dir` keeps your real settings and logs out of the way.
- `--server HOST --ports 5201 --duration 30s --start` starts a test; `--stop-after MS` stops it;
  `--trace FILE` logs how iperf3 was started and stopped.
- `--benchmark quick|extended` opens the server benchmark and starts it (point `IPERFDASH_DATA` at a folder whose
  `servers-cache.json` lists local servers to test it offline).
- Desktop apps: `--snapshot out.png [--delay MS] [--open servers|settings|benchmark]` renders the window to a PNG and exits.
  Use it to check both desktop apps look the same after a UI change.
- Terminal app: `--once --width 110 --height 34` prints one frame as plain text; `--exit-after MS` quits.
- A local server for end-to-end tests: `iperf3 -s -p 5201`, then test against `127.0.0.1`.

## Commits

- One feature per commit, covering Core, both desktop apps, the terminal app (if it applies) and the README.
- Say in the message which apps changed. If a change is deliberately for one platform only, say so and why.
