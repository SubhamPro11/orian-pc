using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public class DownloadAndSecurityTests
{
    [Theory]
    [InlineData(PlatformType.Android)]
    [InlineData(PlatformType.TV)]
    public async Task DownloadService_RejectsNonPcApps(PlatformType platform)
    {
        using var http = new HttpClient();
        var svc = new DownloadService(http, Path.Combine(Path.GetTempPath(), "OrionDlTest_" + Guid.NewGuid().ToString("N")));
        var app = new AppItem { Id = "non-pc", Name = "Non PC", Platform = platform };
        var variant = new AppVariant { Url = "https://example.com/app.apk", FileName = "app.apk" };

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.EnqueueAsync(app, variant));
    }

    [Theory]
    [InlineData("../evil.exe")]
    [InlineData("sub/evil.exe")]
    [InlineData("sub\\evil.exe")]
    [InlineData("C:\\evil.exe")]
    [InlineData("")]
    public void PathSecurity_RejectsUnsafeFileNames(string fileName)
    {
        Assert.Throws<InvalidOperationException>(() => PathSecurity.SanitizeFileName(fileName));
    }

    [Fact]
    public void SafeExtractZip_BlocksZipSlipTraversal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "OrionZipSlip_" + Guid.NewGuid().ToString("N"));
        var zipPath = Path.Combine(tempRoot, "malicious.zip");
        var extractDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(tempRoot);

        try
        {
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("../../escaped.txt");
                using var sw = new StreamWriter(entry.Open());
                sw.Write("pwned");
            }

            Assert.Throws<InvalidOperationException>(() => PathSecurity.SafeExtractZip(zipPath, extractDir));
            Assert.False(File.Exists(Path.Combine(tempRoot, "escaped.txt")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task DownloadService_FailsOnSha256Mismatch_AndSucceedsOnMatch()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "OrionSha_" + Guid.NewGuid().ToString("N"));
        try
        {
            var payload = Encoding.UTF8.GetBytes("orion-installer-payload");
            var expectedHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

            using var http = new HttpClient(new StubBytesHandler(payload));
            var svc = new DownloadService(http, tempDir);
            var app = new AppItem { Id = "tool", Name = "Tool", Version = "1.0.0", Platform = PlatformType.PC };

            var badVariant = new AppVariant
            {
                Url = "https://example.com/tool.exe",
                FileName = "tool.exe",
                PackageType = PackageType.Exe,
                Sha256 = "0000000000000000000000000000000000000000000000000000000000000000"
            };
            var badItem = await svc.EnqueueAsync(app, badVariant);
            Assert.Equal(DownloadStatus.Failed, badItem.Status);

            var goodVariant = new AppVariant
            {
                Url = "https://example.com/tool-good.exe",
                FileName = "tool-good.exe",
                PackageType = PackageType.Exe,
                Sha256 = expectedHash
            };
            var goodItem = await svc.EnqueueAsync(app, goodVariant);
            Assert.Equal(DownloadStatus.Completed, goodItem.Status);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task InstallerService_RequiresConfirmation_AndExtractsSafeZip()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "OrionInst_" + Guid.NewGuid().ToString("N"));
        var zipPath = Path.Combine(tempRoot, "app.zip");
        var installRoot = Path.Combine(tempRoot, "apps");
        var dbPath = Path.Combine(tempRoot, "portable.json");
        Directory.CreateDirectory(tempRoot);

        try
        {
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("bin/tool.exe");
                using var sw = new StreamWriter(entry.Open());
                sw.Write("exe-bytes");
            }

            var installer = new InstallerService(dbPath);
            var dl = new DownloadItem
            {
                AppId = "safe-tool",
                AppName = "Safe Tool",
                Version = "1.2.0",
                FileName = "app.zip",
                LocalFilePath = zipPath,
                PackageType = PackageType.Zip
            };

            // Declined confirmation -> does not extract
            var declined = await installer.InstallAsync(dl, installRoot, (_, _) => Task.FromResult(false));
            Assert.False(declined);
            Assert.False(File.Exists(Path.Combine(installRoot, "safe-tool", "bin", "tool.exe")));

            // Accepted confirmation -> extracts safely and records portable entry
            var accepted = await installer.InstallAsync(dl, installRoot, (_, _) => Task.FromResult(true));
            Assert.True(accepted);
            Assert.True(File.Exists(Path.Combine(installRoot, "safe-tool", "bin", "tool.exe")));
            Assert.True(File.Exists(dbPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void InstalledAppsService_DetectsUpdatesForPcAppsOnly()
    {
        var svc = new InstalledAppsService();
        var catalog = new List<AppItem>
        {
            new() { Id = "obsidian", Name = "Obsidian", Platform = PlatformType.PC, Version = "1.7.7", LatestVersion = "1.7.7" },
            new() { Id = "termux", Name = "Termux", Platform = PlatformType.Android, Version = "0.119.0", LatestVersion = "0.119.0" }
        };
        var installed = new List<InstalledAppInfo>
        {
            new() { Id = "obsidian", DisplayName = "Obsidian", DisplayVersion = "1.7.4" },
            new() { Id = "termux", DisplayName = "Termux", DisplayVersion = "0.118.1" }
        };

        var updates = svc.FindAvailableUpdates(catalog, installed);
        Assert.Single(updates);
        Assert.Equal("obsidian", updates[0].CatalogApp.Id);
        Assert.Equal("1.7.7", updates[0].AvailableVersion);
    }

    private sealed class StubBytesHandler(byte[] data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(data)
            };
            resp.Content.Headers.ContentLength = data.Length;
            return Task.FromResult(resp);
        }
    }
}
