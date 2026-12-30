using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using OrionStore.Models;

namespace OrionStore.Services;

public interface IDnsOverHttpsService
{
    Task<IPAddress[]> ResolveAsync(string host, bool preferDoh, CancellationToken ct = default);
    Task<IPAddress[]> QueryDohAsync(string host, CancellationToken ct = default);
    Task<ConnectionTestResult> RunConnectionTestAsync(CancellationToken ct = default);
}

public sealed class DnsOverHttpsService : IDnsOverHttpsService
{
    private static readonly (string Name, string Endpoint, IPAddress[] BootstrapIps)[] Providers =
    [
        ("Cloudflare DoH", "https://cloudflare-dns.com/dns-query", [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("1.0.0.1")]),
        ("Google DoH", "https://dns.google/resolve", [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.4.4")])
    ];

    private readonly HttpClient _dohHttp;
    private readonly ILogService? _log;

    public DnsOverHttpsService(HttpClient? dohHttp = null, ILogService? log = null)
    {
        _log = log;
        _dohHttp = dohHttp ?? CreateBootstrapHttpClient();
    }

    private static HttpClient CreateBootstrapHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = async (ctx, token) =>
            {
                var host = ctx.DnsEndPoint.Host;
                IPAddress[] ips = host switch
                {
                    "cloudflare-dns.com" => Providers[0].BootstrapIps,
                    "dns.google" => Providers[1].BootstrapIps,
                    _ => await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, token)
                };

                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(ips, ctx.DnsEndPoint.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        // Standard TLS validation + SNI remain fully enabled
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
    }

    public async Task<IPAddress[]> ResolveAsync(string host, bool preferDoh, CancellationToken ct = default)
    {
        if (IPAddress.TryParse(host, out var literal))
            return [literal];

        if (preferDoh)
        {
            var dohIps = await QueryDohAsync(host, ct);
            if (dohIps.Length > 0) return dohIps;
            return await SystemLookupAsync(host, ct);
        }

        try
        {
            var sys = await SystemLookupAsync(host, ct);
            if (sys.Length > 0) return sys;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogInfo($"System DNS failed for '{host}' ({ex.Message}); retrying via DNS-over-HTTPS.");
        }

        var fallback = await QueryDohAsync(host, ct);
        if (fallback.Length > 0) return fallback;

        throw new SocketException((int)SocketError.HostNotFound);
    }

    public async Task<IPAddress[]> QueryDohAsync(string host, CancellationToken ct = default)
    {
        foreach (var (name, endpoint, _) in Providers)
        {
            try
            {
                var url = $"{endpoint}?name={Uri.EscapeDataString(host)}&type=A";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Accept.ParseAdd("application/dns-json");

                using var resp = await _dohHttp.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) continue;

                var json = await resp.Content.ReadAsStringAsync(ct);
                var parsed = ParseDnsJson(json);
                if (parsed.Length > 0)
                    return parsed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.LogInfo($"{name} lookup failed for '{host}': {ex.Message}");
            }
        }

        return [];
    }

    public static IPAddress[] ParseDnsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
                return [];

            var ips = new List<IPAddress>();
            foreach (var ans in answers.EnumerateArray())
            {
                if (ans.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.Number && t.GetInt32() != 1)
                    continue;
                if (ans.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String &&
                    IPAddress.TryParse(d.GetString(), out var ip) &&
                    !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any))
                {
                    ips.Add(ip);
                }
            }
            return [.. ips];
        }
        catch
        {
            return [];
        }
    }

    private static async Task<IPAddress[]> SystemLookupAsync(string host, CancellationToken ct)
    {
        var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct);
        return addrs.Where(ip => !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any)).ToArray();
    }

    public async Task<ConnectionTestResult> RunConnectionTestAsync(CancellationToken ct = default)
    {
        var lines = new List<string>();
        bool sysDnsOk = false;
        bool dohOk = false;
        bool mirrorOk = false;

        try
        {
            var sys = await SystemLookupAsync("cdn.jsdelivr.net", ct);
            sysDnsOk = sys.Length > 0;
            lines.Add(sysDnsOk
                ? $"System DNS: OK (cdn.jsdelivr.net -> {sys[0]})"
                : "System DNS: Returned no usable IPv4 address.");
        }
        catch (Exception ex)
        {
            lines.Add($"System DNS: Failed ({ex.Message})");
        }

        var dohIps = await QueryDohAsync("raw.githubusercontent.com", ct);
        dohOk = dohIps.Length > 0;
        lines.Add(dohOk
            ? $"DNS-over-HTTPS (Cloudflare/Google): OK (raw.githubusercontent.com -> {dohIps[0]})"
            : "DNS-over-HTTPS: Could not reach Cloudflare or Google DoH.");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, "https://cdn.jsdelivr.net/gh/RookieEnough/Orion-Data@main/config.json");
            using var resp = await _dohHttp.SendAsync(req, ct);
            mirrorOk = resp.IsSuccessStatusCode;
            lines.Add(mirrorOk
                ? $"Catalog Mirror (jsDelivr): OK (HTTP {(int)resp.StatusCode})"
                : $"Catalog Mirror (jsDelivr): Returned HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            lines.Add($"Catalog Mirror (jsDelivr): Unreachable ({ex.Message})");
        }

        string summary = (sysDnsOk, dohOk, mirrorOk) switch
        {
            (true, _, true) => "Connection healthy. Catalog mirrors and DNS are reachable.",
            (false, true, true) => "System DNS failed, but DNS-over-HTTPS works. Enable DoH for reliable lookups.",
            (false, false, false) => "No internet connection or HTTPS traffic is blocked by a firewall/proxy.",
            (_, _, false) => "DNS resolved, but catalog mirror HTTPS request failed. Check firewall or proxy settings.",
            _ => "Partial connectivity detected. Review details below."
        };

        return new ConnectionTestResult
        {
            Success = mirrorOk,
            Summary = summary,
            Details = string.Join("\n", lines)
        };
    }
}
