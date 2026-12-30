using System.Diagnostics;
using System.Net;
using System.Net.Http;
using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public class Section8bTests
{
    [Fact]
    public void AppDetailLogic_ResolvesAllStates_AndNeverShowsFalseUpdateForUnknownVersion()
    {
        var unknownUpd = new UpdateItem
        {
            CatalogApp = new AppItem { Id = "app-1", Name = "App1" },
            InstalledApp = new InstalledAppInfo { Id = "app-1", DisplayName = "App1", DisplayVersion = "unknown" },
            AvailableVersion = "2.0.0"
        };
        var resUnknown = AppDetailLogic.ResolvePrimaryAction(true, "app-1", "App1", [], [unknownUpd], []);
        Assert.Equal("Install", resUnknown.Label);

        var validUpd = new UpdateItem
        {
            CatalogApp = new AppItem { Id = "app-1", Name = "App1" },
            InstalledApp = new InstalledAppInfo { Id = "app-1", DisplayName = "App1", DisplayVersion = "1.0.0" },
            AvailableVersion = "2.0.0"
        };
        Assert.Equal("Update", AppDetailLogic.ResolvePrimaryAction(true, "app-1", "App1", [], [validUpd], []).Label);

        var installed = new InstalledAppInfo { Id = "app-1", DisplayName = "App1", DisplayVersion = "2.0.0" };
        var resInstalled = AppDetailLogic.ResolvePrimaryAction(true, "app-1", "App1", [], [], [installed]);
        Assert.Equal("Open", resInstalled.Label);
        Assert.True(resInstalled.CanReinstall);

        var activeDl = new DownloadItem { AppId = "app-1", Status = DownloadStatus.Downloading, ProgressPercent = 42 };
        var resDl = AppDetailLogic.ResolvePrimaryAction(true, "app-1", "App1", [activeDl], [], []);
        Assert.Equal("Downloading (42%)", resDl.Label);
        Assert.True(resDl.IsDownloading);

        Assert.Equal("Switch device", AppDetailLogic.ResolvePrimaryAction(false, "app-1", "App1", [], [], []).Label);
    }

    [Fact]
    public void DownloadProgressHelper_SmoothsSpeedAndEta_AndStripsQueryStrings()
    {
        var (bps1, text1) = DownloadProgressHelper.ComputeSmoothedSpeedAndEta(0, 2 * 1024 * 1024, 1.0, 2 * 1024 * 1024, 10 * 1024 * 1024);
        Assert.Equal(2 * 1024 * 1024, bps1);
        Assert.Contains("2.0 MB/s", text1);
        Assert.Contains("4s left", text1);

        // EMA smoothing prevents sudden spike
        var (bps2, _) = DownloadProgressHelper.ComputeSmoothedSpeedAndEta(bps1, 10 * 1024 * 1024, 1.0, 4 * 1024 * 1024, 10 * 1024 * 1024);
        Assert.InRange(bps2, 3.5 * 1024 * 1024, 4.5 * 1024 * 1024);

        var raw = "GET https://objects.githubusercontent.com/file.exe?X-Amz-Signature=secret123&token=abc failed";
        var stripped = DownloadProgressHelper.StripQueryString(raw);
        Assert.DoesNotContain("secret123", stripped);
        Assert.DoesNotContain("token=abc", stripped);
        Assert.Contains("https://objects.githubusercontent.com/file.exe", stripped);

        var redacted = FileLogService.RedactSecrets(raw);
        Assert.DoesNotContain("secret123", redacted);

        var failedItem = new DownloadItem { Status = DownloadStatus.Failed, ErrorMessage = "Technical 503" };
        Assert.True(failedItem.HasFailure);
        Assert.Contains("connection", failedItem.FriendlyFailureSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ChangelogFormatter_StripsHtmlAndImages_FormatsSafeText()
    {
        var md = """
        # Release 2.0
        <script>alert('xss')</script>
        <img src="https://evil.com/tracker.png" />
        ![badge](https://evil.com/badge.png)
        - Added **fast** search
        * Fixed [link text](https://github.com/org/repo)
        """;
        var safe = ChangelogFormatter.FormatSafe(md);
        Assert.Contains("RELEASE 2.0", safe);
        Assert.DoesNotContain("<script>", safe);
        Assert.DoesNotContain("<img", safe);
        Assert.DoesNotContain("![badge]", safe);
        Assert.Contains("• Added fast search", safe);
        Assert.Contains("• Fixed link text (https://github.com/org/repo)", safe);
    }

    [Fact]
    public async Task ScreenshotCacheService_EnforcesHttpsCapSizeAndCaches()
    {
        var urls = new List<string>
        {
            "http://insecure.example.com/1.png",
            "ftp://bad.example.com/2.png"
        };
        for (int i = 0; i < 15; i++)
            urls.Add($"https://cdn.example.com/{i}.png");

        var filtered = ScreenshotCacheService.FilterAllowedUrls(urls);
        Assert.Equal(ScreenshotCacheService.MaxScreenshots, filtered.Count);
        Assert.All(filtered, u => Assert.StartsWith("https://", u));

        var dir = Path.Combine(Path.GetTempPath(), $"orion-shots-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            }));
            var svc = new ScreenshotCacheService(http, dir);
            var local = await svc.FetchAndCacheAsync("https://cdn.example.com/0.png");
            Assert.NotNull(local);
            Assert.True(File.Exists(local!));

            Assert.Null(await svc.FetchAndCacheAsync("http://insecure.example.com/1.png"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CachedCatalogLoad_CompletesUnderTwoSeconds()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"orion-perf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var apps = Enumerable.Range(1, 300)
                .Select(i => new { id = $"app-{i}", name = $"App {i}", platform = "pc", repoUrl = "https://github.com/o/r" });
            await File.WriteAllTextAsync(Path.Combine(dir, "cached_apps.json"), System.Text.Json.JsonSerializer.Serialize(apps));

            var svc = new CatalogService(new HttpClient(), cacheDir: dir);
            var sw = Stopwatch.StartNew();
            var res = await svc.LoadCachedCatalogAsync();
            sw.Stop();

            Assert.NotNull(res);
            Assert.Equal(300, res!.Apps.Count);
            Assert.True(sw.ElapsedMilliseconds < 2000, $"Cached load took {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
