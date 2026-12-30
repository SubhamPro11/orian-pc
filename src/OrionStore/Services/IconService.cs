using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace OrionStore.Services;

public sealed record IconRequest(
    string CacheKey,
    string? CatalogIconUrl = null,
    string? WinGetIconUrl = null,
    string? ExecutablePath = null,
    string? GitHubOwner = null);

public interface IIconService
{
    Task<string?> ResolveIconPathAsync(IconRequest request, CancellationToken ct = default);
    string GetMonogram(string? appName);
}

public sealed class IconService : IIconService
{
    public const long MaxIconBytes = 1024 * 1024; // 1 MB
    public const int MaxMemoryCacheEntries = 512;

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".webp", ".ico", ".gif", ".bmp"];

    private readonly HttpClient _http;
    private readonly ILogService? _log;
    private readonly string _cacheDir;
    private readonly SemaphoreSlim _gate = new(6, 6);
    private readonly ConcurrentDictionary<string, Task<string?>> _inflight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string?> _memoryPathCache = new(StringComparer.OrdinalIgnoreCase);

    public IconService(HttpClient http, ILogService? log = null, string? cacheDir = null)
    {
        _http = http;
        _log = log;
        _cacheDir = cacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Cache",
            "Icons");
    }

    public Task<string?> ResolveIconPathAsync(IconRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.CacheKey))
            return Task.FromResult<string?>(null);

        if (_memoryPathCache.TryGetValue(request.CacheKey, out var memPath))
        {
            if (memPath == null || File.Exists(memPath))
                return Task.FromResult(memPath);
            _memoryPathCache.TryRemove(request.CacheKey, out _);
        }

        var cached = FindCachedFile(request.CacheKey);
        if (cached != null)
        {
            CacheInMemory(request.CacheKey, cached);
            return Task.FromResult<string?>(cached);
        }

        var task = _inflight.GetOrAdd(request.CacheKey, _ => ResolveInternalAsync(request, ct));
        return task;
    }

    private void CacheInMemory(string key, string? path)
    {
        if (_memoryPathCache.Count >= MaxMemoryCacheEntries)
        {
            _memoryPathCache.Clear();
        }
        _memoryPathCache[key] = path;
    }

    private async Task<string?> ResolveInternalAsync(IconRequest request, CancellationToken ct)
    {
        try
        {
            await _gate.WaitAsync(ct);
            try
            {
                var cached = FindCachedFile(request.CacheKey);
                if (cached != null) return cached;

                // 1. Catalog icon URL
                if (IsValidHttpUrl(request.CatalogIconUrl))
                {
                    var path = await TryDownloadAndCacheAsync(request.CacheKey, request.CatalogIconUrl!, ct).ConfigureAwait(false);
                    if (path != null) { CacheInMemory(request.CacheKey, path); return path; }
                }

                // 2. WinGet manifest icon URL
                if (IsValidHttpUrl(request.WinGetIconUrl))
                {
                    var path = await TryDownloadAndCacheAsync(request.CacheKey, request.WinGetIconUrl!, ct).ConfigureAwait(false);
                    if (path != null) { CacheInMemory(request.CacheKey, path); return path; }
                }

                // 3. Icon from installed EXE / DisplayIcon
                if (!string.IsNullOrWhiteSpace(request.ExecutablePath) && File.Exists(request.ExecutablePath))
                {
                    var path = await TryExtractLocalIconAsync(request.CacheKey, request.ExecutablePath, ct).ConfigureAwait(false);
                    if (path != null) { CacheInMemory(request.CacheKey, path); return path; }
                }

                // 4. Publisher's GitHub avatar
                if (!string.IsNullOrWhiteSpace(request.GitHubOwner))
                {
                    var avatarUrl = $"https://github.com/{Uri.EscapeDataString(request.GitHubOwner.Trim())}.png?size=128";
                    var path = await TryDownloadAndCacheAsync(request.CacheKey, avatarUrl, ct).ConfigureAwait(false);
                    if (path != null) { CacheInMemory(request.CacheKey, path); return path; }
                }

                // 5. Fallback to plain monogram (handled by UI)
                CacheInMemory(request.CacheKey, null);
                return null;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _log?.LogError($"Icon resolve failed for '{request.CacheKey}'", ex);
            return null;
        }
        finally
        {
            _inflight.TryRemove(request.CacheKey, out _);
        }
    }

    private async Task<string?> TryDownloadAndCacheAsync(string cacheKey, string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;

            if (resp.Content.Headers.ContentLength is > MaxIconBytes)
            {
                _log?.LogInfo($"Skipped oversized icon ({resp.Content.Headers.ContentLength} bytes): {url}");
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buffer = new byte[16384];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > MaxIconBytes)
                {
                    _log?.LogInfo($"Aborted oversized icon (> {MaxIconBytes} bytes): {url}");
                    return null;
                }
                ms.Write(buffer, 0, read);
            }

            var bytes = ms.ToArray();
            var ext = DetectImageExtension(bytes);
            if (ext == null) return null;

            return await WriteCacheFileAsync(cacheKey, ext, bytes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<string?> TryExtractLocalIconAsync(string cacheKey, string exeOrIconPath, CancellationToken ct)
    {
        try
        {
            var ext = Path.GetExtension(exeOrIconPath).ToLowerInvariant();
            if (ImageExtensions.Contains(ext))
            {
                var info = new FileInfo(exeOrIconPath);
                if (info.Length is > 0 and <= MaxIconBytes)
                {
                    var bytes = await File.ReadAllBytesAsync(exeOrIconPath, ct);
                    var detected = DetectImageExtension(bytes);
                    if (detected != null)
                        return await WriteCacheFileAsync(cacheKey, detected, bytes, ct);
                }
            }

            var file = await StorageFile.GetFileFromPathAsync(exeOrIconPath);
            using var thumb = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 64);
            if (thumb == null || thumb.Size == 0 || thumb.Size > MaxIconBytes)
                return null;

            using var netStream = thumb.AsStreamForRead();
            using var ms = new MemoryStream();
            await netStream.CopyToAsync(ms, ct);
            var pngBytes = ms.ToArray();
            var thumbExt = DetectImageExtension(pngBytes);
            if (thumbExt == null) return null;

            return await WriteCacheFileAsync(cacheKey, thumbExt, pngBytes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private string? FindCachedFile(string cacheKey)
    {
        if (!Directory.Exists(_cacheDir)) return null;
        var hash = HashKey(cacheKey);
        foreach (var ext in ImageExtensions)
        {
            var candidate = Path.Combine(_cacheDir, hash + ext);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private async Task<string> WriteCacheFileAsync(string cacheKey, string ext, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(_cacheDir);
        var path = Path.Combine(_cacheDir, HashKey(cacheKey) + ext);
        await File.WriteAllBytesAsync(path, bytes, ct);
        return path;
    }

    private static string HashKey(string key)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(key.Trim().ToLowerInvariant()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public string GetMonogram(string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return "?";
        var parts = appName.Trim()
            .Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        var single = parts[0];
        return single.Length >= 2
            ? $"{char.ToUpperInvariant(single[0])}{char.ToUpperInvariant(single[1])}"
            : char.ToUpperInvariant(single[0]).ToString();
    }

    public static string? DetectImageExtension(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return null;

        // PNG: 89 50 4E 47
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            return ".png";

        // JPEG: FF D8 FF
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return ".jpg";

        // GIF: GIF8
        if (data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x38)
            return ".gif";

        // WEBP: RIFF....WEBP
        if (data.Length >= 12 &&
            data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
            data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
            return ".webp";

        // ICO: 00 00 01 00
        if (data[0] == 0x00 && data[1] == 0x00 && data[2] == 0x01 && data[3] == 0x00)
            return ".ico";

        // BMP: BM
        if (data[0] == 0x42 && data[1] == 0x4D)
            return ".bmp";

        return null;
    }

    private static bool IsValidHttpUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        url != "#" &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
         uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase));
}
