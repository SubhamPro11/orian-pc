using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public class CatalogDepthTests
{
    private static string ResolveSnapshotPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "local_apps.json.gz");
        if (File.Exists(path)) return path;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "OrionStore", "Assets", "local_apps.json.gz");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return path;
    }

    private static byte[] CompressJson(string json)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            gz.Write(bytes, 0, bytes.Length);
        }
        return ms.ToArray();
    }

    private static string SignSearchIndex(ECDsa key, byte[] gzBytes, long revision, string publishedAt = "2026-12-30T10:00:00Z")
    {
        var hash = Convert.ToHexString(SHA256.HashData(gzBytes)).ToLowerInvariant();
        var canonical = CatalogSignatureService.BuildSearchIndexCanonicalPayload(revision, publishedAt, hash);
        var sigBytes = key.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return JsonSerializer.Serialize(new CatalogSignatureManifest
        {
            Revision = revision,
            PublishedAt = publishedAt,
            AppsSha256 = hash,
            Signature = Convert.ToBase64String(sigBytes)
        });
    }

    [Fact]
    public void EmbeddedSnapshot_Exists_IsUnder512Kb_AndContainsPcAppsOnly()
    {
        var path = ResolveSnapshotPath();

        Assert.True(File.Exists(path), $"Embedded snapshot not found at {path}");
        var info = new FileInfo(path);
        Assert.InRange(info.Length, 100, 512 * 1024);

        using var fs = File.OpenRead(path);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        var json = reader.ReadToEnd();
        Assert.False(string.IsNullOrWhiteSpace(json));

        var apps = CatalogParser.ParseApps(json);
        Assert.NotEmpty(apps);
        Assert.All(apps, a => Assert.Equal(PlatformType.PC, a.Platform));
    }

    [Fact]
    public async Task LoadCachedCatalogAsync_NewerDiskCacheWinsOverEmbeddedSnapshot()
    {
        var tempCache = Path.Combine(Path.GetTempPath(), $"orion-cache-wins-{Guid.NewGuid():N}");
        var tempAssetDir = Path.Combine(tempCache, "Assets");
        Directory.CreateDirectory(tempAssetDir);
        try
        {
            var snapPath = Path.Combine(tempAssetDir, "local_apps.json.gz");
            await File.WriteAllBytesAsync(snapPath, CompressJson("""[{"id":"snap-1","name":"SnapshotApp","platform":"pc","repoUrl":"https://github.com/a/b"}]"""));
            await File.WriteAllTextAsync(Path.Combine(tempAssetDir, "local_apps.meta.json"), """{"builtAtUtc":"2026-01-01T00:00:00Z"}""");

            var cachePath = Path.Combine(tempCache, "cached_apps.json");
            await File.WriteAllTextAsync(cachePath, """[{"id":"cache-1","name":"CachedApp","platform":"pc","repoUrl":"https://github.com/a/b"}]""");
            File.SetLastWriteTimeUtc(cachePath, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));

            var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
            var service = new CatalogService(http, cacheDir: tempCache, embeddedSnapshotPath: snapPath);

            var result = await service.LoadCachedCatalogAsync();

            Assert.NotNull(result);
            Assert.Equal("Offline Cache", result!.SourceName);
            Assert.Single(result.Apps);
            Assert.Equal("CachedApp", result.Apps[0].Name);
        }
        finally
        {
            try { Directory.Delete(tempCache, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LoadSearchIndexAsync_VerifiesSignature_CachesDaily_AndRejectsTamperedOrRollback()
    {
        var tempCache = Path.Combine(Path.GetTempPath(), $"orion-idx-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempCache);
        using var kp = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubPem = kp.ExportSubjectPublicKeyInfoPem();
        try
        {
            var v2Gz = CompressJson("""[{"id":"idx-1","name":"ओरियन App","platform":"pc","repoUrl":"https://github.com/a/b","version":"2.0"}]""");
            var v2Sig = SignSearchIndex(kp, v2Gz, revision: 2);

            var v1Gz = CompressJson("""[{"id":"idx-1","name":"OldApp","platform":"pc","repoUrl":"https://github.com/a/b","version":"1.0"}]""");
            var v1Sig = SignSearchIndex(kp, v1Gz, revision: 1);

            var badSig = SignSearchIndex(kp, CompressJson("[]"), revision: 5);

            string mode = "bad_sig";
            int networkCalls = 0;
            var http = new HttpClient(new StubHandler(req =>
            {
                networkCalls++;
                var p = req.RequestUri!.AbsolutePath;
                if (mode == "bad_sig")
                {
                    return p.EndsWith(".sig.json")
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(badSig, Encoding.UTF8, "application/json") }
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v2Gz) };
                }
                if (mode == "rev2")
                {
                    return p.EndsWith(".sig.json")
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v2Sig, Encoding.UTF8, "application/json") }
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v2Gz) };
                }
                return p.EndsWith(".sig.json")
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v1Sig, Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v1Gz) };
            }));

            var log = new TestLog();
            var sigSvc = new CatalogSignatureService(pubPem, tempCache);
            var service = new CatalogService(http, log: log, cacheDir: tempCache, signatureService: sigSvc);

            // Bad signature is rejected and never cached
            var badApps = await service.LoadSearchIndexAsync();
            Assert.Empty(badApps);
            Assert.False(File.Exists(Path.Combine(tempCache, "search_index.json.gz")));

            // Valid rev 2 succeeds and caches locally (including non-ASCII/Devanagari name!)
            mode = "rev2";
            var rev2Apps = await service.LoadSearchIndexAsync();
            Assert.True(rev2Apps.Count == 1, $"Expected 1 app, got {rev2Apps.Count}. Logs: {string.Join(" | ", log.Logs)}");
            Assert.Equal("ओरियन App", rev2Apps[0].Name);
            Assert.True(File.Exists(Path.Combine(tempCache, "search_index.json.gz")));

            // Within 24 hours: uses verified disk cache without hitting network
            int callsBefore = networkCalls;
            var cachedApps = await service.LoadSearchIndexAsync();
            Assert.Single(cachedApps);
            Assert.Equal(callsBefore, networkCalls);

            // Force re-fetch with rollback (rev 1) -> rejected, never returns OldApp
            File.Delete(Path.Combine(tempCache, "search_index_checked.txt"));
            mode = "rev1";
            var rev1Apps = await service.LoadSearchIndexAsync();
            Assert.DoesNotContain(rev1Apps, a => a.Name == "OldApp");
        }
        finally
        {
            try { Directory.Delete(tempCache, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ValidateSearchIndexApps_EnforcesPcOnlyAllowedHostsAndFieldLimits()
    {
        var items = new List<AppItem>
        {
            new() { Id = "ok-gh", Name = "GoodGH", Platform = PlatformType.PC, RepoUrl = "https://github.com/org/repo" },
            new() { Id = "ok-gl", Name = "GoodGL", Platform = PlatformType.PC, RepoUrl = "https://gitlab.com/org/repo" },
            new() { Id = "ok-cb", Name = "GoodCB", Platform = PlatformType.PC, RepoUrl = "https://codeberg.org/org/repo" },
            new() { Id = "android-skip", Name = "Android", Platform = PlatformType.Android, RepoUrl = "https://github.com/org/repo" },
            new() { Id = "bad-host", Name = "Evil", Platform = PlatformType.PC, RepoUrl = "https://evil.example.com/org/repo" },
            new() { Id = "bad-scheme", Name = "Insecure", Platform = PlatformType.PC, RepoUrl = "http://github.com/org/repo" },
            new() { Id = "too-long", Name = new string('x', 130), Platform = PlatformType.PC, RepoUrl = "https://github.com/org/repo" }
        };

        var validated = CatalogService.ValidateSearchIndexApps(items);
        Assert.Equal(3, validated.Count);
        Assert.DoesNotContain(validated, a => a.Id == "android-skip");
    }

    [Fact]
    public void MergeShardApps_NeverOverridesExistingOrHiddenEntries()
    {
        var existing = new List<AppItem>
        {
            new() { Id = "app-1", Name = "AdminReplacedName", Platform = PlatformType.PC }
        };
        var hiddenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "hidden-1" };
        var indexApps = new List<AppItem>
        {
            new() { Id = "app-1", Name = "IndexOverrideAttempt", Platform = PlatformType.PC },
            new() { Id = "hidden-1", Name = "HiddenApp", Platform = PlatformType.PC },
            new() { Id = "new-1", Name = "NewIndexApp", Platform = PlatformType.PC }
        };

        var added = CatalogService.MergeShardApps(existing, indexApps, hiddenIds);

        Assert.Equal(1, added);
        Assert.Equal(2, existing.Count);
        Assert.Equal("AdminReplacedName", existing.Single(a => a.Id == "app-1").Name);
        Assert.DoesNotContain(existing, a => a.Id == "hidden-1");
        Assert.Contains(existing, a => a.Id == "new-1");
    }

    [Fact]
    public async Task OfflineFallback_FreshnessReflectsCacheTimestamp_NotCheckTime()
    {
        var tempCache = Path.Combine(Path.GetTempPath(), $"orion-fresh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempCache);
        try
        {
            var cachePath = Path.Combine(tempCache, "cached_apps.json");
            await File.WriteAllTextAsync(cachePath, """[{"id":"c1","name":"CachedApp","platform":"pc","repoUrl":"https://github.com/a/b"}]""");
            var fiveHoursAgo = DateTime.UtcNow.AddHours(-5);
            File.SetLastWriteTimeUtc(cachePath, fiveHoursAgo);

            var http = new HttpClient(new StubHandler(_ => throw new HttpRequestException("Offline")));
            var service = new CatalogService(http, cacheDir: tempCache);

            var result = await service.LoadCatalogAsync();

            Assert.True(result.IsFromCache);
            Assert.NotNull(result.UpdatedAtUtc);
            Assert.InRange(Math.Abs((result.UpdatedAtUtc!.Value.UtcDateTime - fiveHoursAgo).TotalSeconds), 0, 5);
            Assert.Equal("Updated 5 hour(s) ago", CatalogService.FormatFreshness(result.UpdatedAtUtc, result.SourceName));
        }
        finally
        {
            try { Directory.Delete(tempCache, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FormatFreshness_FormatsRelativeTimesAndEmbeddedBuildDate()
    {
        var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal("Updated just now", CatalogService.FormatFreshness(now.AddSeconds(-20), "GitHub", now));
        Assert.Equal("Updated 15 minute(s) ago", CatalogService.FormatFreshness(now.AddMinutes(-15), "GitHub", now));
        Assert.Equal("Updated 2 hour(s) ago", CatalogService.FormatFreshness(now.AddHours(-2), "jsDelivr", now));
        Assert.Equal("Updated 3 day(s) ago", CatalogService.FormatFreshness(now.AddDays(-3), "Cache", now));
        Assert.Equal("Embedded offline snapshot (built 2026-05-01)", CatalogService.FormatFreshness(now, "Embedded Snapshot", now));
        Assert.Equal("Not yet refreshed", CatalogService.FormatFreshness(null, "Offline", now));
    }

    private sealed class TestLog : ILogService
    {
        public List<string> Logs { get; } = [];
        public void LogInfo(string message) => Logs.Add(message);
        public void LogError(string message, Exception? ex = null) => Logs.Add($"{message}: {ex?.Message}");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
