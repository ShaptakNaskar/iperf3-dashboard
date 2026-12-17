using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IperfDash;

/// <summary>
/// Everything a user can change, shared by the GUI and the TUI. Stored as JSON in %LocalAppData%\IperfDash
/// (~/.local/share/IperfDash on Linux), or next to the executable when a settings.json already sits there
/// ("portable mode").
/// Nothing about a particular user's line or location is assumed: there is no default server and no default plan.
/// </summary>
public sealed class AppSettings
{
    public const string DefaultServerListUrl = "https://export.iperf3serverlist.net/listed_iperf3_servers.json";
    public const string DefaultIperfReleaseRepo = "ar51an/iperf3-win-builds";
    public const string DefaultIperfAssetPattern = @"^iperf-[\d.]+-win64\.zip$";

    // ---- test ----
    public string Server { get; set; } = "";
    public string Ports { get; set; } = "5201";
    /// <summary>Human-readable description of the chosen server, e.g. "SG · Singapore · OVH".</summary>
    public string ServerLabel { get; set; } = "";
    public int Streams { get; set; } = 4;
    public int DurationSec { get; set; } = 60;
    public bool Download { get; set; } = true;
    /// <summary>Warm-up seconds left out of the results (iperf3 -O).</summary>
    public int OmitSec { get; set; } = 3;
    /// <summary>Extra iperf3 arguments appended verbatim (advanced).</summary>
    public string ExtraArgs { get; set; } = "";

    // ---- your connection ----
    /// <summary>Your plan's speed in Mbps; 0 = not set (plan line and plan percentages are hidden).</summary>
    public double PlanMbps { get; set; }
    /// <summary>Seconds below this share of the plan count as "slow".</summary>
    public double LowPercent { get; set; } = 80;
    /// <summary>Seconds below this share of the plan count as "dips".</summary>
    public double DipPercent { get; set; } = 50;

    // ---- locations / sources ----
    /// <summary>Full path to iperf3(.exe); empty = find it automatically.</summary>
    public string IperfPath { get; set; } = "";
    /// <summary>Where run logs go; empty = the default folder.</summary>
    public string LogsFolder { get; set; } = "";
    public string ServerListUrl { get; set; } = DefaultServerListUrl;
    /// <summary>GitHub "owner/repo" whose latest release provides Windows iperf3 builds.</summary>
    public string IperfReleaseRepo { get; set; } = DefaultIperfReleaseRepo;
    /// <summary>Regex picking the release asset to download.</summary>
    public string IperfAssetPattern { get; set; } = DefaultIperfAssetPattern;

    // ---- view ----
    public double ChartRangeSec { get; set; } = 300;

    // --------------------------------------------------------------------------------------

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>
    /// Folder for settings, logs, the server-list cache and downloaded iperf3: %IPERFDASH_DATA% if set,
    /// else the executable's folder if it contains settings.json (portable), else %LocalAppData%\IperfDash.
    /// </summary>
    public static string DataDir { get; } = ResolveDataDir();

    public static string FilePath => System.IO.Path.Combine(DataDir, "settings.json");

    public string EffectiveLogsFolder =>
        string.IsNullOrWhiteSpace(LogsFolder) ? System.IO.Path.Combine(DataDir, "logs") : LogsFolder;

    public double LowMbps => PlanMbps * LowPercent / 100;
    public double DipMbps => PlanMbps * DipPercent / 100;
    public bool HasPlan => PlanMbps > 0;

    static string ResolveDataDir()
    {
        var env = Environment.GetEnvironmentVariable("IPERFDASH_DATA");
        if (!string.IsNullOrWhiteSpace(env)) return System.IO.Path.GetFullPath(env);
        var portable = System.IO.Path.Combine(AppContext.BaseDirectory, "settings.json");
        if (File.Exists(portable)) return AppContext.BaseDirectory;
        return System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IperfDash");
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new();
        }
        catch (Exception) { /* unreadable settings: fall back to defaults */ }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception) { /* settings are a convenience; never crash over them */ }
    }

    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    /// <summary>Applies command-line overrides (--server, --ports, --streams, --duration, --upload/--download, --plan, --iperf, --omit).</summary>
    public void ApplyOverrides(IReadOnlyDictionary<string, string> o)
    {
        if (o.TryGetValue("server", out var v)) { Server = v; ServerLabel = ""; }
        if (o.TryGetValue("ports", out v)) Ports = v;
        if (o.TryGetValue("streams", out v) && int.TryParse(v, out int n)) Streams = n;
        if (o.TryGetValue("duration", out v) && Durations.TryParse(v, out n)) DurationSec = n;
        if (o.TryGetValue("omit", out v) && int.TryParse(v, out n)) OmitSec = n;
        if (o.ContainsKey("upload")) Download = false;
        if (o.ContainsKey("download")) Download = true;
        if (o.TryGetValue("plan", out v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double p)) PlanMbps = p;
        if (o.TryGetValue("iperf", out v)) IperfPath = v;
    }

    /// <summary>Returns a problem description, or null if the test settings are usable.</summary>
    public string? ValidateTest()
    {
        if (string.IsNullOrWhiteSpace(Server)) return "Choose a server first";
        if (Server.Any(char.IsWhiteSpace) || Server.IndexOfAny(['"', '\'', '&', '|', '<', '>', '^']) >= 0)
            return "The server name contains invalid characters";
        if (PortList.Parse(Ports) == null) return "Ports must look like 5201, 5201-5210 or 5201,5203";
        if (Streams is < 1 or > 128) return "Streams must be between 1 and 128";
        if (DurationSec is < 1 or > 86400) return "Duration must be between 1 second and 24 hours";
        if (OmitSec is < 0 or > 60) return "Warm-up must be between 0 and 60 seconds";
        return null;
    }
}

public static class PortList
{
    /// <summary>"5201", "5201-5210" or "5201, 5203, 5205-5207" → ports; null if malformed.</summary>
    public static List<int>? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var ports = new List<int>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var range = part.Split('-', StringSplitOptions.TrimEntries);
            if (range.Length == 1 && int.TryParse(range[0], out int p) && p is > 0 and < 65536) ports.Add(p);
            else if (range.Length == 2 && int.TryParse(range[0], out int a) && int.TryParse(range[1], out int b)
                     && a is > 0 and < 65536 && b >= a && b < 65536 && b - a < 200)
                for (int i = a; i <= b; i++) ports.Add(i);
            else return null;
        }
        return ports.Count > 0 ? ports.Distinct().ToList() : null;
    }
}

public static partial class Durations
{
    [GeneratedRegex(@"^\s*(?:(\d+)\s*h)?\s*(?:(\d+)\s*m(?:in)?)?\s*(?:(\d+)\s*s?)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Rx();

    /// <summary>Parses "90", "90s", "5m", "1h", "1h30m", "2h 15m 10s".</summary>
    public static bool TryParse(string? text, out int seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = Rx().Match(text);
        if (!m.Success || (!m.Groups[1].Success && !m.Groups[2].Success && !m.Groups[3].Success)) return false;
        long total = 0;
        if (m.Groups[1].Success) total += long.Parse(m.Groups[1].Value) * 3600;
        if (m.Groups[2].Success) total += long.Parse(m.Groups[2].Value) * 60;
        if (m.Groups[3].Success) total += long.Parse(m.Groups[3].Value);
        if (total is <= 0 or > 86400) return false;
        seconds = (int)total;
        return true;
    }

    /// <summary>Short form: "45s", "5m", "1h", "1h30m", "24h".</summary>
    public static string Format(int seconds)
    {
        int h = seconds / 3600, m = seconds / 60 % 60, s = seconds % 60;
        var parts = new List<string>();
        if (h > 0) parts.Add($"{h}h");
        if (m > 0) parts.Add($"{m}m");
        if (s > 0 || parts.Count == 0) parts.Add($"{s}s");
        return string.Concat(parts);
    }
}

public static class Cli
{
    static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase) { "start", "upload", "download", "once", "help" };

    /// <summary>First non-option argument is a log path; "--key value" / "--flag" pairs go into the dictionary.</summary>
    public static (string? Path, Dictionary<string, string> Opts) Parse(string[] args)
    {
        string? path = null;
        var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                string key = a[2..];
                bool takesValue = !Flags.Contains(key) && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
                opts[key] = takesValue ? args[++i] : "true";
            }
            else path ??= System.IO.Path.GetFullPath(a);
        }
        return (path, opts);
    }

    /// <summary>Most recently written log in the logs folder, or null.</summary>
    public static string? NewestLog(AppSettings s)
    {
        try
        {
            var dir = new DirectoryInfo(s.EffectiveLogsFolder);
            return dir.Exists
                ? dir.EnumerateFiles("*.txt").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName
                : null;
        }
        catch (Exception) { return null; }
    }
}
