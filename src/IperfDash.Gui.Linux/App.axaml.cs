using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace IperfDash;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var (path, opts) = Cli.Parse(desktop.Args ?? []);
            var settings = AppSettings.Load();
            settings.ApplyOverrides(opts);
            var log = new IperfLog(path ?? Cli.NewestLog(settings) ?? "");
            desktop.MainWindow = new MainWindow(log, settings, opts);
        }
        base.OnFrameworkInitializationCompleted();
    }
}

static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Windows: short-lived helper that types Ctrl+C into iperf3's console (see ConsoleControl).
        if (args.Length == 2 && args[0] == ConsoleControl.HelperFlag)
            return ConsoleControl.HelperMain(args[1]);

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the Avalonia designer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect();
}
