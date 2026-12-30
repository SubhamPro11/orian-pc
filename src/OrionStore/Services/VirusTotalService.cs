using System.Net;
using System.Text.Json;
using OrionStore.Models;

namespace OrionStore.Services;

public interface IVirusTotalService
{
    Task<VirusTotalReport> LookupHashAsync(string sha256, CancellationToken ct = default);
}

public sealed class VirusTotalService : IVirusTotalService
{
    private static readonly TimeSpan NotScannedCacheTtl = TimeSpan.FromMinutes(15);
    private readonly HttpClient _http;
    private readonly ICredentialService _credentials;
    private readonly string _cachePath;

    public VirusTotalService(HttpClient http, ICredentialService credentials, string? cacheDir = null)
    {
        _http = http;
        _credentials = credentials;
        var dir = cacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Cache");
        _cachePath = Path.Combine(dir, "vt_cache.json");
    }

    public async Task<VirusTotalReport> LookupHashAsync(string sha256, CancellationToken ct = default)
    {
        var cleanHash = sha256.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(cleanHash))
        {
            return new VirusTotalReport { Status = VirusTotalStatus.OfflineOrError, Summary = "Missing SHA-256 hash." };
        }

        // Check disk cache first (short TTL for NotScanned 404 results)
        var cache = LoadCache();
        if (cache.TryGetValue(cleanHash, out var cached))
        {
            bool expired = cached.Status == VirusTotalStatus.NotScanned &&
                           DateTimeOffset.UtcNow - cached.CachedAtUtc > NotScannedCacheTtl;
            if (!expired)
            {
                return new VirusTotalReport
                {
                    Status = cached.Status,
                    Sha256 = cleanHash,
                    MaliciousCount = cached.MaliciousCount,
                    SuspiciousCount = cached.SuspiciousCount,
                    HarmlessCount = cached.HarmlessCount,
                    UndetectedCount = cached.UndetectedCount,
                    Summary = cached.Summary,
                    FromCache = true,
                    CachedAtUtc = cached.CachedAtUtc
                };
            }
        }

        var apiKey = _credentials.GetVirusTotalApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new VirusTotalReport
            {
                Status = VirusTotalStatus.NoApiKey,
                Sha256 = cleanHash,
                Summary = "No VirusTotal API key configured in Settings."
            };
        }

        try
        {
            var uri = new Uri($"https://www.virustotal.com/api/v3/files/{Uri.EscapeDataString(cleanHash)}");
            if (!uri.Host.Equals("www.virustotal.com", StringComparison.OrdinalIgnoreCase) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("VirusTotal API key may only be sent to https://www.virustotal.com.");

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Add("x-apikey", apiKey);

            using var resp = await _http.SendAsync(req, ct);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                var notScanned = new VirusTotalReport
                {
                    Status = VirusTotalStatus.NotScanned,
                    Sha256 = cleanHash,
                    Summary = "Not scanned on VirusTotal yet (hash unknown, not uploaded).",
                    CachedAtUtc = DateTimeOffset.UtcNow
                };
                cache[cleanHash] = notScanned;
                SaveCache(cache);
                return notScanned;
            }

            if ((int)resp.StatusCode == 429)
            {
                return new VirusTotalReport
                {
                    Status = VirusTotalStatus.RateLimited,
                    Sha256 = cleanHash,
                    Summary = "VirusTotal rate limit reached (free tier allows 4 requests/minute)."
                };
            }

            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new VirusTotalReport
                {
                    Status = VirusTotalStatus.OfflineOrError,
                    Sha256 = cleanHash,
                    Summary = "VirusTotal API key was rejected."
                };
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new VirusTotalReport
                {
                    Status = VirusTotalStatus.OfflineOrError,
                    Sha256 = cleanHash,
                    Summary = $"VirusTotal lookup failed (HTTP {(int)resp.StatusCode})."
                };
            }

            var body = await resp.Content.ReadAsStringAsync(ct);
            if (body.TrimStart().StartsWith('<'))
            {
                return new VirusTotalReport
                {
                    Status = VirusTotalStatus.OfflineOrError,
                    Sha256 = cleanHash,
                    Summary = "VirusTotal returned an HTML page instead of JSON."
                };
            }

            using var doc = JsonDocument.Parse(body);
            var stats = doc.RootElement
                .GetProperty("data")
                .GetProperty("attributes")
                .GetProperty("last_analysis_stats");

            int mal = GetInt(stats, "malicious");
            int susp = GetInt(stats, "suspicious");
            int harm = GetInt(stats, "harmless");
            int undet = GetInt(stats, "undetected");
            int total = mal + susp + harm + undet;

            var report = new VirusTotalReport
            {
                Status = VirusTotalStatus.Available,
                Sha256 = cleanHash,
                MaliciousCount = mal,
                SuspiciousCount = susp,
                HarmlessCount = harm,
                UndetectedCount = undet,
                Summary = $"{mal} malicious, {susp} suspicious out of {total} vendors (evidence only, not a guarantee)."
            };

            cache[cleanHash] = report;
            SaveCache(cache);
            return report;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new VirusTotalReport
            {
                Status = VirusTotalStatus.OfflineOrError,
                Sha256 = cleanHash,
                Summary = $"VirusTotal unavailable: {ex.Message}"
            };
        }
    }

    private static int GetInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetInt32() : 0;

    private Dictionary<string, VirusTotalReport> LoadCache()
    {
        try
        {
            if (!File.Exists(_cachePath)) return new(StringComparer.OrdinalIgnoreCase);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, VirusTotalReport>>(File.ReadAllText(_cachePath));
            return loaded != null
                ? new Dictionary<string, VirusTotalReport>(loaded, StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveCache(Dictionary<string, VirusTotalReport> cache)
    {
        try
        {
            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_cachePath, JsonSerializer.Serialize(cache));
        }
        catch
        {
            // Ignore cache write errors
        }
    }
}
