using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;

namespace IperfDash;

/// <summary>One entry of a public iperf3 server list.</summary>
public sealed class PublicServer
{
    public string Host { get; init; } = "";
    public string Ports { get; init; } = "5201";
    public string Options { get; init; } = "";
    /// <summary>Advertised capacity as published (often Gbps, may be blank).</summary>
    public string Speed { get; init; } = "";
    public string Continent { get; init; } = "";
    public string Country { get; init; } = "";
    public string Site { get; init; } = "";
    public string Provider { get; init; } = "";

    /// <summary>Measured TCP connect time in ms; null = not measured, -1 = unreachable.</summary>
    public double? LatencyMs { get; set; }

    public bool SupportsReverse => Options.Contains("-R", StringComparison.OrdinalIgnoreCase);
    public string Label => string.Join(" · ", new[] { Country, Site, Provider }.Where(x => x.Length > 0));
    public int FirstPort => PortList.Parse(Ports)?[0] ?? 5201;
    public string LatencyText => LatencyMs switch { null => "", < 0 => "no reply", var ms => $"{ms:0} ms" };
    /// <summary>Sort key: measured first (closest first), then unreachable, then unmeasured.</summary>
    public double LatencySort => LatencyMs switch { null => 1e9, < 0 => 1e8, var ms => ms.Value };
}

public static class ServerList
{
    static readonly HttpClient Http = CreateHttp();

    static string CachePath => Path.Combine(AppSettings.DataDir, "servers-cache.json");

    public sealed record Result(List<PublicServer> Servers, DateTime FetchedUtc, bool FromCache, string? Error);

    /// <summary>Loads the list from the cache (if fresher than a day and not forced) or from <paramref name="url"/>.</summary>
    public static async Task<Result> LoadAsync(string url, bool refresh, CancellationToken ct = default)
    {
        var cache = new FileInfo(CachePath);
        if (!refresh && cache.Exists && DateTime.UtcNow - cache.LastWriteTimeUtc < TimeSpan.FromDays(1))
        {
            var cached = TryParse(await File.ReadAllTextAsync(cache.FullName, ct));
            if (cached is { Count: > 0 }) return new Result(cached, cache.LastWriteTimeUtc, true, null);
        }

        try
        {
            string json = await Http.GetStringAsync(url, ct);
            var list = TryParse(json) ?? throw new InvalidDataException("The server list is not in the expected format.");
            Directory.CreateDirectory(AppSettings.DataDir);
            await File.WriteAllTextAsync(CachePath, json, ct);
            return new Result(list, DateTime.UtcNow, false, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (cache.Exists)
            {
                var cached = TryParse(await File.ReadAllTextAsync(cache.FullName, ct));
                if (cached != null) return new Result(cached, cache.LastWriteTimeUtc, true, ex.Message);
            }
            return new Result(new List<PublicServer>(), DateTime.MinValue, false, ex.Message);
        }
    }

    /// <summary>
    /// Accepts an array of objects. Known keys from export.iperf3serverlist.net are used
    /// ("IP/HOST", "PORT", "OPTIONS", "GB/S", "CONTINENT", "COUNTRY", "SITE", "PROVIDER"), plus a few common aliases.
    /// </summary>
    public static List<PublicServer>? TryParse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var list = new List<PublicServer>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                string host = Get(e, "IP/HOST", "HOST", "host", "server", "address");
                if (host.Length == 0 || host.Any(char.IsWhiteSpace)) continue;
                list.Add(new PublicServer
                {
                    Host = host,
                    Ports = Get(e, "PORT", "PORTS", "port", "ports") is { Length: > 0 } p ? p : "5201",
                    Options = Get(e, "OPTIONS", "options"),
                    Speed = Get(e, "GB/S", "SPEED", "speed"),
                    Continent = Get(e, "CONTINENT", "continent"),
                    Country = Get(e, "COUNTRY", "country"),
                    Site = Get(e, "SITE", "CITY", "site", "city"),
                    Provider = Get(e, "PROVIDER", "provider"),
                });
            }
            return list;
        }
        catch (JsonException) { return null; }

        static string Get(JsonElement e, params string[] names)
        {
            foreach (var n in names)
                if (e.TryGetProperty(n, out var v))
                    return (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString())?.Trim() ?? "";
            return "";
        }
    }

    /// <summary>
    /// Round-trip time in ms (a rough distance indicator), or -1. Uses ICMP ping so iperf3 servers aren't disturbed;
    /// falls back to timing a TCP connect to the first port only when the host ignores ping.
    /// </summary>
    public static async Task<double> ProbeAsync(string host, int port, int timeoutMs = 2000, CancellationToken ct = default)
    {
        try
        {
            using var ping = new System.Net.NetworkInformation.Ping();
            var reply = await ping.SendPingAsync(host, TimeSpan.FromMilliseconds(timeoutMs), cancellationToken: ct);
            if (reply.Status == System.Net.NetworkInformation.IPStatus.Success) return Math.Max(1, reply.RoundtripTime);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* fall through to TCP */ }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            using var sock = new Socket(SocketType.Stream, ProtocolType.Tcp);
            var sw = Stopwatch.StartNew();
            await sock.ConnectAsync(host, port, cts.Token);
            return sw.Elapsed.TotalMilliseconds;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return -1; }
    }

    /// <summary>Probes many servers with limited parallelism; <paramref name="onEach"/> fires as each finishes.</summary>
    public static async Task ProbeAllAsync(IEnumerable<PublicServer> servers, Action<PublicServer> onEach, CancellationToken ct = default)
    {
        await Parallel.ForEachAsync(servers, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct },
            async (s, token) =>
            {
                s.LatencyMs = await ProbeAsync(s.Host, s.FirstPort, 2000, token);
                onEach(s);
            });
    }

    static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("iperf3-dashboard");
        return http;
    }
}
