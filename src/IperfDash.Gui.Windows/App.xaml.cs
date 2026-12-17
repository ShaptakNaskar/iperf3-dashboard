using System.Windows;

namespace IperfDash;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length == 2 && e.Args[0] == ConsoleControl.HelperFlag)
        {
            Shutdown(ConsoleControl.HelperMain(e.Args[1]));
            return;
        }

        base.OnStartup(e);
        var (path, opts) = Cli.Parse(e.Args);
        var settings = AppSettings.Load();
        settings.ApplyOverrides(opts);
        var log = new IperfLog(path ?? Cli.NewestLog(settings) ?? "");

        var window = new MainWindow(log, settings, opts);
        MainWindow = window;
        window.Show();
    }
}
