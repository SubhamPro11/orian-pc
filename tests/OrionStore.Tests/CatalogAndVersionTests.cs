using System.Net;
using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public class CatalogParserTests
{
    [Fact]
    public void ParseApps_SkipsInvalidEntriesWithoutCrashing()
    {
        const string json = """
        [
          "not-an-object",
          { "id": "", "name": "Missing Id" },
          { "id": "no-name" },
          {
            "id": "powertoys",
            "name": "PowerToys",
            "platform": "Windows",
            "githubRepo": "microsoft/PowerToys",
            "downloadUrl": "https://example.com/setup.exe",
            "icon": "javascript:alert(1)"
          },
          {
            "id": "termux",
            "name": "Termux",
            "platform": "Android",
            "githubRepo": "termux/termux-app"
          }
        ]
        """;

        var apps = CatalogParser.ParseApps(json);

        Assert.Equal(2, apps.Count);
        Assert.Equal("powertoys", apps[0].Id);
        Assert.Equal(PlatformType.PC, apps[0].Platform);
        Assert.True(apps[0].IsPcApp);
        Assert.Equal("#", apps[0].IconUrl);
        Assert.Equal(SourceProvider.GitHub, apps[0].SourceProvider);

        Assert.Equal("termux", apps[1].Id);
        Assert.Equal(PlatformType.Android, apps[1].Platform);
        Assert.False(apps[1].IsPcApp);
    }

    [Fact]
    public void ParseApps_MalformedJson_ReturnsEmptyList()
    {
        var apps = CatalogParser.ParseApps("{ not valid json");
        Assert.Empty(apps);
    }

    [Theory]
    [InlineData("PC", PlatformType.PC)]
    [InlineData("Windows", PlatformType.PC)]
    [InlineData("windows", PlatformType.PC)]
    [InlineData("Android", PlatformType.Android)]
    [InlineData("TV", PlatformType.TV)]
    [InlineData("unknown", PlatformType.Unknown)]
    [InlineData(null, PlatformType.Unknown)]
    public void ParsePlatform_NormalizesCorrectly(string? raw, PlatformType expected)
    {
        Assert.Equal(expected, CatalogParser.ParsePlatform(raw));
    }

    [Fact]
    public void ParseConfig_ParsesMaintenanceAndNotice()
    {
        const string json = """
        {
          "appsJsonUrl": "https://raw.githubusercontent.com/RookieEnough/Orion-Data/main/apps.json",
          "maintenanceMode": true,
          "maintenanceMessage": "Syncing mirrors",
          "notice": { "id": "n1", "title": "Notice", "message": "Hello", "show": true }
        }
        """;

        var cfg = CatalogParser.ParseConfig(json);
        Assert.NotNull(cfg);
        Assert.True(cfg!.MaintenanceMode);
        Assert.Equal("Syncing mirrors", cfg.MaintenanceMessage);
        Assert.NotNull(cfg.Notice);
        Assert.True(cfg.Notice!.Show);
    }
}

public class VersionServiceTests
{
    [Theory]
    [InlineData("1.7.7", "1.7.4", 1)]
    [InlineData("v2.0.0", "1.99.9", 1)]
    [InlineData("1.2", "1.2.0", 0)]
    [InlineData("1.0.0", "1.0.0-beta.1", 1)]
    [InlineData("1.0.0-beta.1", "1.0.0-alpha.2", 1)]
    [InlineData("0.85.0", "0.86.0", -1)]
    public void Compare_OrdersSemverCorrectly(string left, string right, int expectedSign)
    {
        var actual = Math.Sign(VersionService.Compare(left, right));
        Assert.Equal(expectedSign, actual);
    }

    [Theory]
    [InlineData("v0.86.0", "0.86.0")]
    [InlineData("PowerToysSetup-0.86.0-x64.exe", "0.86.0")]
    [InlineData("3.0.0-RC1", "3.0.0-RC1")]
    public void ExtractVersion_ExtractsExpectedVersion(string input, string expected)
    {
        Assert.Equal(expected, VersionService.ExtractVersion(input));
    }

    [Theory]
    [InlineData("app-nightly.exe", "nightly", false, UpdateStream.Nightly)]
    [InlineData("app.exe", "v1.0.0-alpha.1", true, UpdateStream.Alpha)]
    [InlineData("app.exe", "v1.0.0-beta.2", true, UpdateStream.Beta)]
    [InlineData("app.exe", "v1.0.0", false, UpdateStream.Stable)]
    public void DetectStream_ClassifiesStreams(string file, string tag, bool pre, UpdateStream expected)
    {
        Assert.Equal(expected, VersionService.DetectStream(file, tag, pre));
    }
}

public class ReleaseAndCacheTests
{
    [Fact]
    public void ParseGitHubOrCodebergReleases_FiltersWindowsAssetsOnly()
    {
        const string json = """
        [
          {
            "tag_name": "v1.7.7",
            "name": "1.7.7",
            "prerelease": false,
            "published_at": "2026-12-11T10:00:00Z",
            "assets": [
              { "name": "Obsidian-1.7.7.AppImage", "browser_download_url": "https://example.com/Obsidian.AppImage", "size": 1000 },
              { "name": "Obsidian-1.7.7-arm64.exe", "browser_download_url": "https://example.com/Obsidian-arm64.exe", "size": 68000000 },
              { "name": "Obsidian-1.7.7.exe", "browser_download_url": "https://example.com/Obsidian.exe", "size": 68400000 }
            ]
          }
        ]
        """;

        var versions = ReleaseService.ParseGitHubOrCodebergReleases(json);
        Assert.Single(versions);
        Assert.Equal("1.7.7", versions[0].Version);
        Assert.Equal(2, versions[0].Variants.Count);
        Assert.Equal("ARM64", versions[0].Variants[0].Arch);
        Assert.Equal(PackageType.Exe, versions[0].Variants[0].PackageType);
    }

    [Fact]
    public async Task CatalogService_FallsBackToOfflineCacheWhenNetworkFails()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "OrionStoreTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "cached_apps.json"),
                """[{"id":"cached-app","name":"Cached App","platform":"PC"}]""");

            using var http = new HttpClient(new AlwaysFailHandler());
            var service = new CatalogService(http, null, tempDir);

            var result = await service.LoadCatalogAsync();

            Assert.True(result.IsFromCache);
            Assert.Single(result.Apps);
            Assert.Equal("cached-app", result.Apps[0].Id);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task CatalogService_TimeoutOnPrimary_FallsBackToMirrorInsteadOfThrowing()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "OrionStoreTimeout_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var http = new HttpClient(new TimeoutPrimarySuccessMirrorHandler());
            var log = new FileLogService(tempDir);
            var service = new CatalogService(http, log, tempDir);

            var result = await service.LoadCatalogAsync();

            Assert.False(result.IsFromCache);
            Assert.Equal("jsDelivr", result.SourceName);
            Assert.Single(result.Apps);
            Assert.Equal("mirror-app", result.Apps[0].Id);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task CatalogService_BadJsonAndOffline_ReturnsPlainErrorMessageAndLogsTechnicalDetails()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "OrionStoreBadJson_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var http = new HttpClient(new BadJsonHandler());
            var log = new FileLogService(tempDir);
            var service = new CatalogService(http, log, tempDir);

            var result = await service.LoadCatalogAsync();

            Assert.Empty(result.Apps);
            Assert.Equal("Couldn't load the catalog. Check your connection.", result.ErrorMessage);
            Assert.True(File.Exists(Path.Combine(tempDir, "orion.log")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private sealed class AlwaysFailHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    private sealed class TimeoutPrimarySuccessMirrorHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
            {
                // Simulate HttpClient.Timeout firing (TaskCanceledException when caller token is not canceled)
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.");
            }
            if (url.Contains("cdn.jsdelivr.net", StringComparison.OrdinalIgnoreCase))
            {
                var body = url.EndsWith("config.json", StringComparison.OrdinalIgnoreCase)
                    ? """{"appsJsonUrl":"https://cdn.jsdelivr.net/gh/RookieEnough/Orion-Data@main/apps.json"}"""
                    : """[{"id":"mirror-app","name":"Mirror App","platform":"PC"}]""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class BadJsonHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{ invalid json") });
    }
}
