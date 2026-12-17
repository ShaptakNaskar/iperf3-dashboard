using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IperfDash;

/// <summary>Finds iperf3, or (on Windows) downloads an official-looking Windows build on request.</summary>
public static class IperfTool
{
    /// <summary>"iperf3.exe" on Windows, "iperf3" elsewhere.</summary>
    public static string ExeName { get; } = OperatingSystem.IsWindows() ? "iperf3.exe" : "iperf3";

    /// <summary>Downloading iperf3 is offered only on Windows; elsewhere it comes from the package manager.</summary>
    public static bool CanInstall => OperatingSystem.IsWindows();

    /// <summary>How to get iperf3 on this system when <see cref="CanInstall"/> is false.</summary>
    public static string InstallHint => OperatingSystem.IsMacOS()
        ? "install it with: brew install iperf3"
        : "install it with your package manager (e.g. apt/dnf/pacman install iperf3)";

    /// <summary>Where downloaded builds are unpacked (one sub-folder per release tag).</summary>
    public static string ManagedDir => Path.Combine(AppSettings.DataDir, "iperf3");

    /// <summary>
    /// Resolution order: the configured path (if set, it must exist), next to this app or a parent folder,
    /// a previously downloaded build, then PATH. Returns null when nothing is found.
    /// </summary>
    public static string? Find(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? Path.GetFullPath(configured) : null;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 4 && dir != null; i++, dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, ExeName);
            if (IsFile(p)) return p;
        }

        try
        {
            var managed = new DirectoryInfo(ManagedDir);
            if (managed.Exists)
            {
                var newest = managed.EnumerateFiles(ExeName, SearchOption.AllDirectories)
                    .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
                if (newest != null) return newest.FullName;
            }
        }
        catch (Exception) { }

        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(d.Trim().Trim('"'), ExeName);
                if (IsFile(p)) return Path.GetFullPath(p);
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>An existing file that, outside Windows, someone may execute.</summary>
    static bool IsFile(string path)
    {
        if (!File.Exists(path)) return false;
        if (OperatingSystem.IsWindows()) return true;
        try
        {
            const UnixFileMode anyExec = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & anyExec) != 0;
        }
        catch (Exception) { return false; }
    }

    /// <summary>First line of "iperf3 --version", e.g. "iperf 3.22.1 (cJSON 1.7.15)", or null.</summary>
    public static string? Version(string exe)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p == null) return null;
            var line = p.StandardOutput.ReadLine();
            if (!p.WaitForExit(4000)) { try { p.Kill(); } catch { } }
            return string.IsNullOrWhiteSpace(line) ? null : line.Trim();
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Downloads the latest release asset matching <paramref name="assetPattern"/> from GitHub repo
    /// <paramref name="repo"/> ("owner/name"), verifies its SHA-256 when the release publishes one,
    /// unpacks it under <see cref="ManagedDir"/> and returns the path to iperf3.exe. Windows only.
    /// </summary>
    public static async Task<string> InstallLatestAsync(string repo, string assetPattern, IProgress<string>? progress,
        CancellationToken ct = default)
    {
        if (!CanInstall)
            throw new PlatformNotSupportedException($"iperf3 downloads are Windows builds; {InstallHint}.");

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("iperf3-dashboard");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        progress?.Report($"Looking up the latest release of {repo}…");
        using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest", ct));
        string tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "latest";
        var rx = new Regex(assetPattern, RegexOptions.IgnoreCase);
        JsonElement? asset = null;
        foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
            if (rx.IsMatch(a.GetProperty("name").GetString() ?? "")) { asset = a; break; }
        if (asset is not { } chosen)
            throw new InvalidOperationException($"No asset in {repo} release {tag} matches \"{assetPattern}\".");

        string name = chosen.GetProperty("name").GetString()!;
        string url = chosen.GetProperty("browser_download_url").GetString()!;
        long size = chosen.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
        string? expected = chosen.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String
            ? dg.GetString() : null;

        string temp = Path.Combine(Path.GetTempPath(), $"iperf3-dashboard-{Guid.NewGuid():N}.zip");
        try
        {
            using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(temp);
                var buf = new byte[81920];
                long done = 0, lastReport = 0;
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n;
                    if (done - lastReport > 256 * 1024 || done == size)
                    {
                        lastReport = done;
                        progress?.Report(size > 0 ? $"Downloading {name}… {done * 100 / size}%" : $"Downloading {name}… {done / 1024} KB");
                    }
                }
            }

            string actual;
            await using (var fs = File.OpenRead(temp))
                actual = "sha256:" + Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));
            if (expected != null && !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Checksum mismatch for {name}: expected {expected}, got {actual}. Nothing was installed.");
            progress?.Report(expected != null ? "Checksum verified. Unpacking…" : "No checksum published for this file. Unpacking…");

            string target = Path.Combine(ManagedDir, string.Concat(tag.Split(Path.GetInvalidFileNameChars())));
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.CreateDirectory(target);
            ZipFile.ExtractToDirectory(temp, target, overwriteFiles: true);

            var exe = Directory.EnumerateFiles(target, "iperf3.exe", SearchOption.AllDirectories).FirstOrDefault()
                      ?? throw new FileNotFoundException($"{name} does not contain iperf3.exe.");
            progress?.Report($"Installed iperf3 {tag}");
            return exe;
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }
}
