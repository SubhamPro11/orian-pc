using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using OrionStore.Models;

namespace OrionStore.Services;

public interface IDownloadService
{
    ObservableCollection<DownloadItem> Queue { get; }
    DownloadOptions Options { get; }
    Task<DownloadItem> EnqueueAsync(AppItem app, AppVariant variant, CancellationToken ct = default);
    void Pause(Guid id);
    Task ResumeAsync(Guid id);
    void Cancel(Guid id);
    Task RetryAsync(Guid id);
}

public sealed class DownloadService : IDownloadService
{
    public const long DefaultMinSplitBytes = 4L * 1024 * 1024; // 4 MB
    public const int MaxGlobalConnections = 6;

    private readonly HttpClient _http;
    private readonly string _downloadDir;
    private readonly long _minSplitBytes;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _tokens = new();
    private readonly SemaphoreSlim _connectionPool = new(MaxGlobalConnections, MaxGlobalConnections);
    private readonly SharedRateLimiter _rateLimiter;

    public ObservableCollection<DownloadItem> Queue { get; } = [];
    public DownloadOptions Options { get; }

    public DownloadService(
        HttpClient http,
        string? downloadDir = null,
        DownloadOptions? options = null,
        long minSplitBytes = DefaultMinSplitBytes)
    {
        _http = http;
        Options = options ?? new DownloadOptions();
        _minSplitBytes = minSplitBytes;
        _rateLimiter = new SharedRateLimiter(Options);
        _downloadDir = downloadDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Downloads");
    }

    public async Task<DownloadItem> EnqueueAsync(AppItem app, AppVariant variant, CancellationToken ct = default)
    {
        if (app.Platform != PlatformType.PC)
            throw new InvalidOperationException($"Downloads are restricted to PC apps. '{app.Name}' targets {app.Platform}.");

        var safeUrl = CatalogParser.SanitizeUrl(variant.Url);
        if (safeUrl == "#")
            throw new InvalidOperationException("Invalid download URL.");

        var rawFileName = string.IsNullOrWhiteSpace(variant.FileName)
            ? Path.GetFileName(new Uri(safeUrl).AbsolutePath)
            : variant.FileName;
        var safeFileName = PathSecurity.SanitizeFileName(rawFileName);

        Directory.CreateDirectory(_downloadDir);
        var localPath = PathSecurity.ResolveConfinedPath(_downloadDir, safeFileName);

        var item = new DownloadItem
        {
            AppId = app.Id,
            AppName = app.Name,
            Version = app.Version,
            Url = safeUrl, // Always store the original URL, never a redirect target
            FileName = safeFileName,
            LocalFilePath = localPath,
            PackageType = variant.PackageType != PackageType.Unknown
                ? variant.PackageType
                : CatalogParser.DeterminePackageType(safeFileName),
            ExpectedSha256 = variant.Sha256,
            IconUrl = app.IconUrl,
            GitHubOwner = app.GitHubOwner,
            TotalBytes = variant.SizeBytes,
            Status = DownloadStatus.Queued,
            StatusDetail = "Queued"
        };

        Queue.Insert(0, item);
        await StartDownloadAsync(item, resume: false, ct);
        return item;
    }

    public void Pause(Guid id)
    {
        var item = Queue.FirstOrDefault(x => x.Id == id);
        if (item == null || item.Status != DownloadStatus.Downloading) return;

        if (_tokens.TryRemove(id, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }

        item.Status = DownloadStatus.Paused;
        item.StatusDetail = "Paused";
    }

    public async Task ResumeAsync(Guid id)
    {
        var item = Queue.FirstOrDefault(x => x.Id == id);
        if (item == null || item.Status != DownloadStatus.Paused) return;
        await StartDownloadAsync(item, resume: true);
    }

    public void Cancel(Guid id)
    {
        var item = Queue.FirstOrDefault(x => x.Id == id);
        if (item == null) return;

        if (_tokens.TryRemove(id, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }

        CleanupParts(item);
        item.Status = DownloadStatus.Cancelled;
        item.StatusDetail = "Cancelled";
    }

    public async Task RetryAsync(Guid id)
    {
        var item = Queue.FirstOrDefault(x => x.Id == id);
        if (item == null) return;
        item.ErrorMessage = null;
        item.BytesDownloaded = 0;
        item.ProgressPercent = 0;
        CleanupParts(item);
        await StartDownloadAsync(item, resume: false);
    }

    private string MetaPathFor(DownloadItem item) =>
        PathSecurity.ResolveConfinedPath(_downloadDir, item.FileName + ".parts.json");

    private string PartPathFor(DownloadItem item, int index) =>
        PathSecurity.ResolveConfinedPath(_downloadDir, $"{item.FileName}.part.{index}");

    private void CleanupParts(DownloadItem item)
    {
        try
        {
            var metaPath = MetaPathFor(item);
            if (File.Exists(metaPath)) File.Delete(metaPath);
            for (int i = 0; i < 8; i++)
            {
                var p = PartPathFor(item, i);
                if (File.Exists(p)) File.Delete(p);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    private async Task StartDownloadAsync(DownloadItem item, bool resume, CancellationToken externalCt = default)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _tokens[item.Id] = cts;

        try
        {
            item.Status = DownloadStatus.Downloading;
            item.StatusDetail = "Connecting...";
            item.ErrorMessage = null;

            // Always re-request the original item.Url (never a stored redirect target)
            var probe = await ProbeServerAsync(item.Url, cts.Token);
            if (probe.ExpiredOrForbiddenStatus is { } statusCode)
            {
                item.Status = DownloadStatus.Failed;
                item.ErrorMessage = $"Download link expired or access was denied (HTTP {(int)statusCode}). Click Retry to fetch a fresh link.";
                item.StatusDetail = "Link expired";
                return;
            }

            var expectedSize = probe.ContentLength ?? item.TotalBytes;
            if (expectedSize is > 0)
            {
                var maxPartsWanted = probe.SupportsRanges && expectedSize.Value >= _minSplitBytes
                    ? Math.Clamp(Options.MaxParts, 1, 4)
                    : 1;
                // Parts and final file live on the same drive (_downloadDir), so peak usage during assembly is 2x size for multi-part
                var requiredBytes = maxPartsWanted > 1 ? expectedSize.Value * 2 : expectedSize.Value;
                EnsureFreeDiskSpace(requiredBytes);
            }

            var maxParts = Math.Clamp(Options.MaxParts, 1, 4);
            if (probe.SupportsRanges && probe.ContentLength is > 0 && maxParts > 1 && probe.ContentLength.Value >= _minSplitBytes)
            {
                item.TotalBytes = probe.ContentLength.Value;
                var usedSingleStreamFallback = await DownloadMultiPartAsync(item, probe, maxParts, cts.Token);
                if (usedSingleStreamFallback)
                {
                    await DownloadSingleStreamAsync(item, probe, resume: false, cts.Token);
                }
            }
            else
            {
                await DownloadSingleStreamAsync(item, probe, resume, cts.Token);
            }

            if (!string.IsNullOrWhiteSpace(item.ExpectedSha256))
            {
                item.Status = DownloadStatus.Verifying;
                item.StatusDetail = "Verifying SHA-256 checksum...";
                var valid = await PathSecurity.VerifySha256Async(item.LocalFilePath, item.ExpectedSha256, cts.Token);
                if (!valid)
                {
                    try { if (File.Exists(item.LocalFilePath)) File.Delete(item.LocalFilePath); } catch { }
                    item.Status = DownloadStatus.Failed;
                    item.ErrorMessage = "SHA-256 checksum mismatch. The downloaded file was removed.";
                    item.StatusDetail = "Checksum mismatch";
                    return;
                }
            }

            item.ProgressPercent = 100;
            item.Status = DownloadStatus.Completed;
            item.StatusDetail = "Ready to install";
        }
        catch (OperationCanceledException)
        {
            if (item.Status != DownloadStatus.Paused)
            {
                item.Status = DownloadStatus.Cancelled;
                item.StatusDetail = "Cancelled";
            }
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            item.Status = DownloadStatus.Failed;
            item.ErrorMessage = ex.Message.Contains("free disk space", StringComparison.OrdinalIgnoreCase)
                ? ex.Message
                : "Not enough free disk space to save the download.";
            item.StatusDetail = "Disk full";
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
        {
            item.Status = DownloadStatus.Failed;
            item.ErrorMessage = $"Download link expired or access was denied (HTTP {(int)ex.StatusCode}). Click Retry to fetch a fresh link.";
            item.StatusDetail = "Link expired";
        }
        catch (Exception ex)
        {
            var safeMsg = DownloadProgressHelper.StripQueryString(ex.Message);
            item.Status = DownloadStatus.Failed;
            item.ErrorMessage = safeMsg;
            item.StatusDetail = $"Failed: {safeMsg}";
        }
        finally
        {
            if (_tokens.TryRemove(item.Id, out var old)) old.Dispose();
        }
    }

    private void EnsureFreeDiskSpace(long requiredBytes)
    {
        var fullDir = Path.GetFullPath(_downloadDir);
        var root = Path.GetPathRoot(fullDir);
        if (string.IsNullOrWhiteSpace(root)) return;

        var drive = new DriveInfo(root);
        if (!drive.IsReady) return;

        if (drive.AvailableFreeSpace < requiredBytes)
        {
            var needMb = Math.Ceiling(requiredBytes / (1024.0 * 1024.0));
            var availMb = Math.Floor(drive.AvailableFreeSpace / (1024.0 * 1024.0));
            throw new IOException(
                $"Not enough free disk space on {root} (need {needMb:F0} MB, {availMb:F0} MB available).",
                unchecked((int)0x80070070));
        }
    }

    private sealed record ServerProbe(
        bool SupportsRanges,
        long? ContentLength,
        string? ETag,
        string? LastModified,
        HttpStatusCode? ExpiredOrForbiddenStatus = null);

    private async Task<ServerProbe> ProbeServerAsync(string url, CancellationToken ct)
    {
        try
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
            using var headResp = await _http.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, ct);
            if (headResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            {
                return new ServerProbe(false, null, null, null, headResp.StatusCode);
            }

            if (headResp.IsSuccessStatusCode)
            {
                var acceptRanges = headResp.Headers.AcceptRanges.Any(r => r.Equals("bytes", StringComparison.OrdinalIgnoreCase));
                var len = headResp.Content.Headers.ContentLength;
                var etag = headResp.Headers.ETag?.Tag;
                var lastMod = headResp.Content.Headers.LastModified?.ToString("O");
                return new ServerProbe(acceptRanges, len, etag, lastMod);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fall through to GET
        }

        return new ServerProbe(false, null, null, null);
    }

    /// <summary>
    /// Returns true if the server ignored Range (e.g. returned 200 OK) and caller must fall back to single-stream.
    /// </summary>
    private async Task<bool> DownloadMultiPartAsync(
        DownloadItem item,
        ServerProbe probe,
        int partCount,
        CancellationToken ct)
    {
        var total = probe.ContentLength!.Value;
        var metaPath = MetaPathFor(item);
        var meta = await TryLoadValidMetaAsync(item, metaPath, total, probe, ct);

        if (meta == null)
        {
            CleanupParts(item);
            var parts = new List<DownloadPartState>(partCount);
            var chunk = total / partCount;
            long cursor = 0;
            for (int i = 0; i < partCount; i++)
            {
                var end = i == partCount - 1 ? total - 1 : cursor + chunk - 1;
                parts.Add(new DownloadPartState { Index = i, Start = cursor, End = end, Downloaded = 0, Completed = false });
                cursor = end + 1;
            }
            meta = new DownloadResumeMetadata
            {
                Url = item.Url,
                TotalBytes = total,
                ETag = probe.ETag,
                LastModified = probe.LastModified,
                Parts = parts
            };
            await SaveMetaAsync(metaPath, meta, ct);
        }

        var partDownloaded = new long[meta.Parts.Count];
        for (int i = 0; i < meta.Parts.Count; i++)
        {
            var p = meta.Parts[i];
            var pPath = PartPathFor(item, p.Index);
            var expectedLen = p.End - p.Start + 1;
            partDownloaded[i] = p.Completed && File.Exists(pPath) && new FileInfo(pPath).Length == expectedLen
                ? expectedLen
                : (File.Exists(pPath) ? new FileInfo(pPath).Length : 0);
        }

        var metaLock = new SemaphoreSlim(1, 1);
        var sw = Stopwatch.StartNew();
        using var partCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int fallbackToSingle = 0;

        var tasks = meta.Parts.Select(async (part, idx) =>
        {
            var expectedLen = part.End - part.Start + 1;
            if (part.Completed && partDownloaded[idx] == expectedLen)
                return;

            var pPath = PartPathFor(item, part.Index);
            var startOffset = part.Start + partDownloaded[idx];
            if (startOffset > part.End)
            {
                part.Completed = true;
                return;
            }

            await _connectionPool.WaitAsync(partCts.Token);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, item.Url);
                req.Headers.Range = new RangeHeaderValue(startOffset, part.End);
                if (!string.IsNullOrWhiteSpace(probe.ETag) && EntityTagHeaderValue.TryParse(probe.ETag, out var etagVal))
                {
                    req.Headers.IfRange = new RangeConditionHeaderValue(etagVal);
                }

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, partCts.Token);
                if (resp.StatusCode == HttpStatusCode.OK)
                {
                    // Server returned 200 to a part request -> discard part and fall back to single-stream
                    Interlocked.Exchange(ref fallbackToSingle, 1);
                    partCts.Cancel();
                    return;
                }

                if (resp.StatusCode != HttpStatusCode.PartialContent)
                {
                    resp.EnsureSuccessStatusCode();
                    Interlocked.Exchange(ref fallbackToSingle, 1);
                    partCts.Cancel();
                    return;
                }

                var cr = resp.Content.Headers.ContentRange;
                if (cr == null || cr.From != startOffset || cr.To != part.End || (cr.Length.HasValue && cr.Length.Value != total))
                {
                    Interlocked.Exchange(ref fallbackToSingle, 1);
                    partCts.Cancel();
                    return;
                }

                var mode = partDownloaded[idx] > 0 ? FileMode.Append : FileMode.Create;
                await using var remote = await resp.Content.ReadAsStreamAsync(partCts.Token);
                await using var fs = new FileStream(pPath, mode, FileAccess.Write, FileShare.None, 65536, true);

                var buffer = new byte[65536];
                int read;
                while ((read = await remote.ReadAsync(buffer, partCts.Token)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), partCts.Token);
                    await _rateLimiter.ThrottleAsync(read, partCts.Token);

                    var newVal = Interlocked.Add(ref partDownloaded[idx], read);
                    part.Downloaded = newVal;

                    var sum = partDownloaded.Sum();
                    item.BytesDownloaded = sum;
                    item.ProgressPercent = Math.Min(100, (double)sum / total * 100.0);
                    var elapsedSec = Math.Max(0.25, sw.Elapsed.TotalSeconds);
                    var speedKb = sum / 1024.0 / elapsedSec;
                    item.StatusDetail = $"{item.ProgressPercent:F0}% · {speedKb:F0} KB/s ({meta.Parts.Count} parts)";
                }

                part.Completed = true;
                await metaLock.WaitAsync(partCts.Token);
                try { await SaveMetaAsync(metaPath, meta, CancellationToken.None); }
                finally { metaLock.Release(); }
            }
            finally
            {
                _connectionPool.Release();
            }
        });

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref fallbackToSingle) == 1 && !ct.IsCancellationRequested)
        {
            CleanupParts(item);
            return true;
        }
        catch
        {
            await metaLock.WaitAsync(CancellationToken.None);
            try { await SaveMetaAsync(metaPath, meta, CancellationToken.None); }
            finally { metaLock.Release(); }
            throw;
        }

        if (Volatile.Read(ref fallbackToSingle) == 1)
        {
            CleanupParts(item);
            return true;
        }

        // Assemble final file sequentially
        item.StatusDetail = "Assembling file...";
        await using (var finalFs = new FileStream(item.LocalFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
        {
            foreach (var part in meta.Parts.OrderBy(p => p.Index))
            {
                var pPath = PartPathFor(item, part.Index);
                await using var pFs = new FileStream(pPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                await pFs.CopyToAsync(finalFs, ct);
            }
        }

        CleanupParts(item);
        return false;
    }

    private async Task<DownloadResumeMetadata?> TryLoadValidMetaAsync(
        DownloadItem item,
        string metaPath,
        long expectedTotal,
        ServerProbe probe,
        CancellationToken ct)
    {
        if (!File.Exists(metaPath)) return null;

        try
        {
            var existing = JsonSerializer.Deserialize<DownloadResumeMetadata>(await File.ReadAllTextAsync(metaPath, ct));
            if (existing == null) return null;
            if (!string.Equals(existing.Url, item.Url, StringComparison.Ordinal)) return null;
            if (existing.TotalBytes != expectedTotal || existing.TotalBytes <= 0) return null;
            if (!string.Equals(existing.ETag, probe.ETag, StringComparison.Ordinal)) return null;
            if (!string.Equals(existing.LastModified, probe.LastModified, StringComparison.Ordinal)) return null;
            if (existing.Parts.Count is < 1 or > 4) return null;

            // Validate contiguous, non-overlapping offsets and actual part files on disk
            var ordered = existing.Parts.OrderBy(p => p.Index).ToList();
            long expectedStart = 0;
            for (int i = 0; i < ordered.Count; i++)
            {
                var p = ordered[i];
                if (p.Index != i) return null;
                if (p.Start != expectedStart || p.End < p.Start || p.End >= expectedTotal) return null;

                var partLen = p.End - p.Start + 1;
                if (p.Downloaded < 0 || p.Downloaded > partLen) return null;

                var pPath = PartPathFor(item, p.Index);
                if (p.Completed)
                {
                    if (!File.Exists(pPath) || new FileInfo(pPath).Length != partLen)
                        return null;
                }
                else if (p.Downloaded > 0)
                {
                    if (!File.Exists(pPath) || new FileInfo(pPath).Length != p.Downloaded)
                        return null;
                }

                expectedStart = p.End + 1;
            }

            if (expectedStart != expectedTotal) return null;
            return existing;
        }
        catch
        {
            return null;
        }
    }

    private async Task DownloadSingleStreamAsync(DownloadItem item, ServerProbe probe, bool resume, CancellationToken ct)
    {
        long existingBytes = 0;
        if (resume && probe.SupportsRanges && File.Exists(item.LocalFilePath))
        {
            existingBytes = new FileInfo(item.LocalFilePath).Length;
        }

        await _connectionPool.WaitAsync(ct);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, item.Url);
            if (existingBytes > 0)
            {
                req.Headers.Range = new RangeHeaderValue(existingBytes, null);
                if (!string.IsNullOrWhiteSpace(probe.ETag) && EntityTagHeaderValue.TryParse(probe.ETag, out var etagVal))
                {
                    req.Headers.IfRange = new RangeConditionHeaderValue(etagVal);
                }
            }

            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            res.EnsureSuccessStatusCode();

            var isPartial = res.StatusCode == HttpStatusCode.PartialContent;
            var contentLength = res.Content.Headers.ContentLength;
            if (contentLength.HasValue)
            {
                item.TotalBytes = isPartial ? existingBytes + contentLength.Value : contentLength.Value;
            }

            var fileMode = isPartial ? FileMode.Append : FileMode.Create;
            long totalRead = isPartial ? existingBytes : 0;
            var sw = Stopwatch.StartNew();

            await using var remoteStream = await res.Content.ReadAsStreamAsync(ct);
            await using var fileStream = new FileStream(item.LocalFilePath, fileMode, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            int read;
            while ((read = await remoteStream.ReadAsync(buffer, ct)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                await _rateLimiter.ThrottleAsync(read, ct);
                totalRead += read;
                item.BytesDownloaded = totalRead;

                var elapsedSec = Math.Max(0.25, sw.Elapsed.TotalSeconds);
                var (_, speedEta) = DownloadProgressHelper.ComputeSmoothedSpeedAndEta(0, totalRead, elapsedSec, totalRead, item.TotalBytes);
                item.SpeedAndEta = speedEta;
                if (item.TotalBytes is > 0)
                {
                    item.ProgressPercent = Math.Min(100, (double)totalRead / item.TotalBytes.Value * 100.0);
                    item.StatusDetail = $"{item.ProgressPercent:F0}%";
                }
                else
                {
                    item.StatusDetail = $"{totalRead / 1024.0:F0} KB";
                }
            }
        }
        finally
        {
            _connectionPool.Release();
        }
    }

    private static async Task SaveMetaAsync(string path, DownloadResumeMetadata meta, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(meta);
        await File.WriteAllTextAsync(path, json, ct);
    }

    private static bool IsDiskFull(IOException ex)
    {
        const int ERROR_HANDLE_DISK_FULL = unchecked((int)0x80070027);
        const int ERROR_DISK_FULL = unchecked((int)0x80070070);
        return ex.HResult == ERROR_HANDLE_DISK_FULL || ex.HResult == ERROR_DISK_FULL ||
               ex.Message.Contains("space", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class SharedRateLimiter(DownloadOptions options)
    {
        private readonly SemaphoreSlim _lock = new(1, 1);
        private long _windowStartMs = Environment.TickCount64;
        private long _bytesInWindow;

        public async Task ThrottleAsync(int bytesRead, CancellationToken ct)
        {
            var limitKb = options.SpeedLimitKBps;
            if (limitKb <= 0 || bytesRead <= 0) return;

            long maxBytesPerSec = limitKb * 1024L;
            int delayMs = 0;

            await _lock.WaitAsync(ct);
            try
            {
                var now = Environment.TickCount64;
                var elapsed = now - _windowStartMs;
                if (elapsed >= 1000)
                {
                    _windowStartMs = now;
                    _bytesInWindow = 0;
                }

                _bytesInWindow += bytesRead;
                if (_bytesInWindow > maxBytesPerSec)
                {
                    var overflowMs = (int)((_bytesInWindow - maxBytesPerSec) * 1000L / maxBytesPerSec);
                    delayMs = Math.Clamp(overflowMs, 10, 500);
                }
            }
            finally
            {
                _lock.Release();
            }

            if (delayMs > 0)
                await Task.Delay(delayMs, ct);
        }
    }
}
