using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace IperfDash;

public partial class SettingsWindow : Window
{
    readonly AppSettings _settings;
    readonly CancellationTokenSource _cts = new();

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        PlanBox.Text = settings.PlanMbps > 0 ? settings.PlanMbps.ToString(CultureInfo.InvariantCulture) : "";
        LowBox.Text = settings.LowPercent.ToString(CultureInfo.InvariantCulture);
        DipBox.Text = settings.DipPercent.ToString(CultureInfo.InvariantCulture);
        OmitBox.Text = settings.OmitSec.ToString();
        ExtraBox.Text = settings.ExtraArgs;
        IperfBox.Text = settings.IperfPath;
        RepoBox.Text = settings.IperfReleaseRepo;
        AssetBox.Text = settings.IperfAssetPattern;
        LogsBox.Text = settings.LogsFolder;
        ListUrlBox.Text = settings.ServerListUrl;
        LogsHint.Text = $"Default: {Path.Combine(AppSettings.DataDir, "logs")}. Each run is saved as its own text file.";
        DataDirText.Text = $"Settings file: {AppSettings.FilePath}";

        IperfBox.TextChanged += (_, _) => ShowIperfStatus();
        BrowseIperfBtn.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Locate iperf3.exe", Filter = "iperf3.exe|iperf3.exe|Programs (*.exe)|*.exe" };
            if (dlg.ShowDialog(this) == true) IperfBox.Text = dlg.FileName;
        };
        DownloadIperfBtn.Click += (_, _) => _ = DownloadAsync();
        BrowseLogsBtn.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Folder for run logs" };
            if (dlg.ShowDialog(this) == true) LogsBox.Text = dlg.FolderName;
        };
        ResetSourcesBtn.Click += (_, _) =>
        {
            ListUrlBox.Text = AppSettings.DefaultServerListUrl;
            RepoBox.Text = AppSettings.DefaultIperfReleaseRepo;
            AssetBox.Text = AppSettings.DefaultIperfAssetPattern;
        };
        SaveBtn.Click += (_, _) => Save();

        SourceInitialized += (_, _) => MainWindow.UseDarkTitleBar(this);
        Loaded += (_, _) => { ShowIperfStatus(); PlanBox.Focus(); };
        Closed += (_, _) => _cts.Cancel();
    }

    void ShowIperfStatus()
    {
        string? exe = IperfTool.Find(IperfBox.Text.Trim());
        if (exe == null)
        {
            IperfStatus.Text = IperfBox.Text.Trim().Length > 0 ? "Not found at that path." : "Not found automatically. Browse to it or download the latest build.";
            IperfStatus.Foreground = MainWindow.Amber;
            return;
        }
        IperfStatus.Foreground = MainWindow.Grey;
        IperfStatus.Text = $"Using {exe}";
        _ = Task.Run(() => IperfTool.Version(exe)).ContinueWith(t =>
        {
            if (t.Result is { } v && IperfTool.Find(IperfBox.Text.Trim()) == exe) IperfStatus.Text = $"Using {exe}  ({v})";
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    async Task DownloadAsync()
    {
        DownloadIperfBtn.IsEnabled = SaveBtn.IsEnabled = false;
        IperfStatus.Foreground = MainWindow.Grey;
        try
        {
            var exe = await IperfTool.InstallLatestAsync(RepoBox.Text.Trim(), AssetBox.Text.Trim(),
                new Progress<string>(m => IperfStatus.Text = m), _cts.Token);
            IperfBox.Text = exe;
        }
        catch (Exception ex)
        {
            IperfStatus.Foreground = MainWindow.Red;
            IperfStatus.Text = $"Download failed: {ex.Message}";
        }
        finally { DownloadIperfBtn.IsEnabled = SaveBtn.IsEnabled = true; }
    }

    void Save()
    {
        double plan = 0;
        if (PlanBox.Text.Trim().Length > 0 && (!TryNum(PlanBox, out plan) || plan < 0)) { Fail("Plan speed must be a number of Mbps (or empty)", PlanBox); return; }
        if (!TryNum(LowBox, out double low) || low is <= 0 or > 100) { Fail("Slow threshold must be 1–100 %", LowBox); return; }
        if (!TryNum(DipBox, out double dip) || dip is <= 0 or > 100) { Fail("Dip threshold must be 1–100 %", DipBox); return; }
        if (!int.TryParse(OmitBox.Text.Trim(), out int omit) || omit is < 0 or > 60) { Fail("Warm-up must be 0–60 seconds", OmitBox); return; }
        string extra = ExtraBox.Text.Trim();
        foreach (var bad in new[] { "--logfile", "-c ", "-p ", "-t ", "-P " })
            if ((" " + extra + " ").Contains(" " + bad, StringComparison.Ordinal)) { Fail($"Remove {bad.Trim()} from the extra arguments; it's set by the app", ExtraBox); return; }
        string list = ListUrlBox.Text.Trim();
        if (!Uri.TryCreate(list, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        { Fail("The server list must be an http(s) URL", ListUrlBox); return; }
        string repo = RepoBox.Text.Trim();
        if (repo.Count(c => c == '/') != 1 || repo.Any(char.IsWhiteSpace)) { Fail("Download source must look like owner/repository", RepoBox); return; }
        try { _ = new System.Text.RegularExpressions.Regex(AssetBox.Text.Trim()); }
        catch (ArgumentException) { Fail("The asset pattern is not a valid regular expression", AssetBox); return; }

        _settings.PlanMbps = plan;
        _settings.LowPercent = low;
        _settings.DipPercent = dip;
        _settings.OmitSec = omit;
        _settings.ExtraArgs = extra;
        _settings.IperfPath = IperfBox.Text.Trim();
        _settings.IperfReleaseRepo = repo;
        _settings.IperfAssetPattern = AssetBox.Text.Trim();
        _settings.LogsFolder = LogsBox.Text.Trim();
        _settings.ServerListUrl = list;
        DialogResult = true;
    }

    static bool TryNum(TextBox box, out double v) =>
        double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)
        || double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out v);

    void Fail(string message, Control field)
    {
        ErrorText.Text = message;
        field.Focus();
    }
}
