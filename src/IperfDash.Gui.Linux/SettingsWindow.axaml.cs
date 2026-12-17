using System.Globalization;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace IperfDash;

public partial class SettingsWindow : Window
{
    readonly AppSettings _settings;
    readonly CancellationTokenSource _cts = new();

    // Designer only.
    public SettingsWindow() : this(new AppSettings()) { }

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

        IperfLabel.Text = IperfTool.ExeName;
        // Downloads are Windows builds; elsewhere iperf3 comes from the package manager.
        DownloadIperfBtn.IsVisible = SourceLabel.IsVisible = SourcePanel.IsVisible = IperfTool.CanInstall;

        IperfBox.TextChanged += (_, _) => ShowIperfStatus();
        BrowseIperfBtn.Click += async (_, _) =>
        {
            if (await MainWindow.PickIperfAsync(this) is { } path) IperfBox.Text = path;
        };
        DownloadIperfBtn.Click += (_, _) => _ = DownloadAsync();
        BrowseLogsBtn.Click += async (_, _) =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder for run logs" });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) LogsBox.Text = path;
        };
        ResetSourcesBtn.Click += (_, _) =>
        {
            ListUrlBox.Text = AppSettings.DefaultServerListUrl;
            RepoBox.Text = AppSettings.DefaultIperfReleaseRepo;
            AssetBox.Text = AppSettings.DefaultIperfAssetPattern;
        };
        SaveBtn.Click += (_, _) => Save();
        CancelBtn.Click += (_, _) => Close(false);

        Opened += (_, _) => { ShowIperfStatus(); PlanBox.Focus(); };
        Closed += (_, _) => _cts.Cancel();
    }

    void ShowIperfStatus()
    {
        string? exe = IperfTool.Find(Txt(IperfBox));
        if (exe == null)
        {
            IperfStatus.Text = Txt(IperfBox).Length > 0 ? "Not found at that path."
                : IperfTool.CanInstall ? "Not found automatically. Browse to it or download the latest build."
                : $"Not found on your PATH: {IperfTool.InstallHint}, or browse to it.";
            IperfStatus.Foreground = MainWindow.Amber;
            return;
        }
        IperfStatus.Foreground = MainWindow.Grey;
        IperfStatus.Text = $"Using {exe}";
        _ = Task.Run(() => IperfTool.Version(exe)).ContinueWith(t =>
        {
            if (t.Result is { } v && IperfTool.Find(Txt(IperfBox)) == exe) IperfStatus.Text = $"Using {exe}  ({v})";
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    async Task DownloadAsync()
    {
        DownloadIperfBtn.IsEnabled = SaveBtn.IsEnabled = false;
        IperfStatus.Foreground = MainWindow.Grey;
        try
        {
            var exe = await IperfTool.InstallLatestAsync(Txt(RepoBox), Txt(AssetBox),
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
        if (Txt(PlanBox).Length > 0 && (!TryNum(PlanBox, out plan) || plan < 0)) { Fail("Plan speed must be a number of Mbps (or empty)", PlanBox); return; }
        if (!TryNum(LowBox, out double low) || low is <= 0 or > 100) { Fail("Slow threshold must be 1–100 %", LowBox); return; }
        if (!TryNum(DipBox, out double dip) || dip is <= 0 or > 100) { Fail("Dip threshold must be 1–100 %", DipBox); return; }
        if (!int.TryParse(Txt(OmitBox), out int omit) || omit is < 0 or > 60) { Fail("Warm-up must be 0–60 seconds", OmitBox); return; }
        string extra = Txt(ExtraBox);
        foreach (var bad in new[] { "--logfile", "-c ", "-p ", "-t ", "-P " })
            if ((" " + extra + " ").Contains(" " + bad, StringComparison.Ordinal)) { Fail($"Remove {bad.Trim()} from the extra arguments; it's set by the app", ExtraBox); return; }
        string list = Txt(ListUrlBox);
        if (!Uri.TryCreate(list, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        { Fail("The server list must be an http(s) URL", ListUrlBox); return; }
        string repo = Txt(RepoBox);
        if (repo.Count(c => c == '/') != 1 || repo.Any(char.IsWhiteSpace)) { Fail("Download source must look like owner/repository", RepoBox); return; }
        try { _ = new System.Text.RegularExpressions.Regex(Txt(AssetBox)); }
        catch (ArgumentException) { Fail("The asset pattern is not a valid regular expression", AssetBox); return; }

        _settings.PlanMbps = plan;
        _settings.LowPercent = low;
        _settings.DipPercent = dip;
        _settings.OmitSec = omit;
        _settings.ExtraArgs = extra;
        _settings.IperfPath = Txt(IperfBox);
        _settings.IperfReleaseRepo = repo;
        _settings.IperfAssetPattern = Txt(AssetBox);
        _settings.LogsFolder = Txt(LogsBox);
        _settings.ServerListUrl = list;
        Close(true);
    }

    static string Txt(TextBox box) => (box.Text ?? "").Trim();

    static bool TryNum(TextBox box, out double v) =>
        double.TryParse(Txt(box), NumberStyles.Float, CultureInfo.InvariantCulture, out v)
        || double.TryParse(Txt(box), NumberStyles.Float, CultureInfo.CurrentCulture, out v);

    void Fail(string message, Control field)
    {
        ErrorText.Text = message;
        field.Focus();
    }
}
