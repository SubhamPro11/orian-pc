using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Net.Http.Headers;
using OrionStore.Models;

namespace OrionStore.Services;

public interface IDownloadService
{
    ObservableCollection<DownloadItem> Queue { get; }
    Task<DownloadItem> EnqueueAsync(AppItem app, AppVariant variant, CancellationToken ct = default);
    void Pause(Guid id);
    Task ResumeAsync(Guid id);
    void Cancel(Guid id);
    Task RetryAsync(Guid id);
}

public sealed class DownloadService : IDownloadService
{
    private readonly HttpClient _http;
    private readonly string _downloadDir;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _tokens = new();

    public ObservableCollection<DownloadItem> Queue { get; } = [];

    public DownloadService(HttpClient http, string? downloadDir = null)
    {
        _http = http;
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
            Url = safeUrl,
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
        await StartDownloadAsync(item, resume: false);
    }

    private async Task StartDownloadAsync(DownloadItem item, bool resume, CancellationToken externalCt = default)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _tokens[item.Id] = cts;

        try
        {
            item.Status = DownloadStatus.Downloading;
            item.StatusDetail = "Downloading...";
            item.ErrorMessage = null;

            long existingBytes = 0;
            if (resume && File.Exists(item.LocalFilePath))
            {
                existingBytes = new FileInfo(item.LocalFilePath).Length;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, item.Url);
            if (existingBytes > 0)
            {
                req.Headers.Range = new RangeHeaderValue(existingBytes, null);
            }

            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            res.EnsureSuccessStatusCode();

            var isPartial = res.StatusCode == System.Net.HttpStatusCode.PartialContent;
            var contentLength = res.Content.Headers.ContentLength;
            if (contentLength.HasValue)
            {
                item.TotalBytes = isPartial ? existingBytes + contentLength.Value : contentLength.Value;
            }

            var fileMode = isPartial ? FileMode.Append : FileMode.Create;
            long totalRead = isPartial ? existingBytes : 0;

            await using (var remoteStream = await res.Content.ReadAsStreamAsync(cts.Token))
            await using (var fileStream = new FileStream(item.LocalFilePath, fileMode, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await remoteStream.ReadAsync(buffer, cts.Token)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                    totalRead += read;
                    item.BytesDownloaded = totalRead;
                    if (item.TotalBytes is > 0)
                    {
                        item.ProgressPercent = Math.Min(100, (double)totalRead / item.TotalBytes.Value * 100.0);
                        item.StatusDetail = $"{item.ProgressPercent:F0}%";
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(item.ExpectedSha256))
            {
                item.Status = DownloadStatus.Verifying;
                item.StatusDetail = "Verifying SHA-256 checksum...";
                var valid = await PathSecurity.VerifySha256Async(item.LocalFilePath, item.ExpectedSha256, cts.Token);
                if (!valid)
                {
                    item.Status = DownloadStatus.Failed;
                    item.ErrorMessage = "SHA-256 checksum mismatch.";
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
        catch (Exception ex)
        {
            item.Status = DownloadStatus.Failed;
            item.ErrorMessage = ex.Message;
            item.StatusDetail = $"Failed: {ex.Message}";
        }
        finally
        {
            if (_tokens.TryRemove(item.Id, out var old)) old.Dispose();
        }
    }
}
