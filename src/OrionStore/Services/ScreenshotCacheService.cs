using System.Security.Cryptography;
using System.Text;

namespace OrionStore.Services;

public sealed class ScreenshotCacheService
{
    public const int MaxScreenshots = 10;
    public const long MaxScreenshotBytes = 5 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly string _cacheDir;

    public ScreenshotCacheService(HttpClient http, string? cacheDir = null)
    {
        _http = http;
        _cacheDir = cacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Cache",
            "Screenshots");
    }

    public static List<string> FilterAllowedUrls(IEnumerable<string> urls)
    {
        var result = new List<string>();
        foreach (var raw in urls)
        {
            if (result.Count >= MaxScreenshots) break;
            if (Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var uri) &&
                uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(uri.ToString());
            }
        }
        return result;
    }

    public async Task<string?> FetchAndCacheAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.ToString()))).ToLowerInvariant();
        var cachedPath = PathSecurity.ResolveConfinedPath(_cacheDir, $"{hash}.img");
        if (File.Exists(cachedPath) && new FileInfo(cachedPath).Length is > 0 and <= MaxScreenshotBytes)
            return cachedPath;

        try
        {
            using var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength > MaxScreenshotBytes) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buf, ct)) > 0)
            {
                total += read;
                if (total > MaxScreenshotBytes) return null;
                ms.Write(buf, 0, read);
            }

            if (total == 0) return null;
            Directory.CreateDirectory(_cacheDir);
            await File.WriteAllBytesAsync(cachedPath, ms.ToArray(), ct);
            return cachedPath;
        }
        catch
        {
            return null;
        }
    }
}
