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

    private static (ECDsa Key, string PublicKeyPem) CreateTestKeyPair()
    {
        var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubPem = ecdsa.ExportSubjectPublicKeyInfoPem();
        return (ecdsa, pubPem);
    }

    private static string SignShardManifest(ECDsa key, string shardKey, string shardJson, long revision, string publishedAt = "2026-12-30T10:00:00Z")
    {
        var hash = CatalogSignatureService.ComputeSha256Hex(shardJson);
        var canonical = CatalogSignatureService.BuildShardCanonicalPayload(shardKey, revision, publishedAt, hash);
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
            // Write an embedded snapshot with build date 2026-01-01
            var snapPath = Path.Combine(tempAssetDir, "local_apps.json.gz");
            var snapJson = """[{"id":"snap-1","name":"SnapshotApp","platform":"pc","repoUrl":"https://github.com/a/b"}]""";
            await using (var fs = File.Create(snapPath))
            await using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
            {
                var bytes = Encoding.UTF8.GetBytes(snapJson);
                await gz.WriteAsync(bytes);
            }
            await File.WriteAllTextAsync(Path.Combine(tempAssetDir, "local_apps.meta.json"), """{"builtAtUtc":"2026-01-01T00:00:00Z"}""");

            // Write a newer disk cache (2026-06-01)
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
    public async Task LoadShardAsync_VerifiesSignature_CachesValid_AndServesOffline()
    {
        var tempCache = Path.Combine(Path.GetTempPath(), $"orion-shard-valid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempCache);
        using var kp = CreateTestKeyPair().Key;
        var pubPem = kp.ExportSubjectPublicKeyInfoPem();
        try
        {
            var shardJson = """
            [
              {
                "id": "shard-app-1",
                "name": "Zed Editor",
                "author": "zed-industries",
                "platform": "pc",
                "repoUrl": "https://github.com/zed-industries/zed",
                "version": "1.0.0"
              }
            ]
            """;
            var sigJson = SignShardManifest(kp, "z", shardJson, revision: 1);

            var failNetwork = false;
            var http = new HttpClient(new StubHandler(req =>
            {
                if (failNetwork) throw new HttpRequestException("Offline");
                if (req.RequestUri!.AbsolutePath.EndsWith("z.sig.json", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sigJson, Encoding.UTF8, "application/json") };
                if (req.RequestUri!.AbsolutePath.EndsWith("z.json", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(shardJson, Encoding.UTF8, "application/json") };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var sigSvc = new CatalogSignatureService(pubPem, tempCache);
            var service = new CatalogService(http, cacheDir: tempCache, signatureService: sigSvc);
            var apps = await service.LoadShardAsync("z");

            Assert.Single(apps);
            Assert.Equal("Zed Editor", apps[0].Name);
            Assert.True(File.Exists(Path.Combine(tempCache, "Shards", "z.json")));
            Assert.True(File.Exists(Path.Combine(tempCache, "Shards", "z.sig.json")));

            failNetwork = true;
            var offlineService = new CatalogService(http, cacheDir: tempCache, signatureService: new CatalogSignatureService(pubPem, tempCache));
            var cachedApps = await offlineService.LoadShardAsync("z");
            Assert.Single(cachedApps);
            Assert.Equal("Zed Editor", cachedApps[0].Name);
        }
        finally
        {
            try { Directory.Delete(tempCache, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LoadShardAsync_RejectsBadSignature_AndRollback()
    {
        var tempCache = Path.Combine(Path.GetTempPath(), $"orion-shard-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempCache);
        using var kp = CreateTestKeyPair().Key;
        var pubPem = kp.ExportSubjectPublicKeyInfoPem();
        try
        {
            var v2Json = """[{"id":"s1","name":"AppV2","platform":"pc","repoUrl":"https://github.com/a/b","version":"2.0"}]""";
            var v2Sig = SignShardManifest(kp, "a", v2Json, revision: 2);

            var v1Json = """[{"id":"s1","name":"AppV1","platform":"pc","repoUrl":"https://github.com/a/b","version":"1.0"}]""";
            var v1Sig = SignShardManifest(kp, "a", v1Json, revision: 1);

            var tamperedSig = SignShardManifest(kp, "wrong-key", v2Json, revision: 5); // wrong shard key / signature

            string mode = "bad_sig";
            var http = new HttpClient(new StubHandler(req =>
            {
                var p = req.RequestUri!.AbsolutePath;
                if (mode == "bad_sig")
                {
                    return p.EndsWith(".sig.json")
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(tamperedSig, Encoding.UTF8, "application/json") }
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v2Json, Encoding.UTF8, "application/json") };
                }
                if (mode == "rev2")
                {
                    return p.EndsWith(".sig.json")
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v2Sig, Encoding.UTF8, "application/json") }
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v2Json, Encoding.UTF8, "application/json") };
                }
                return p.EndsWith(".sig.json")
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v1Sig, Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v1Json, Encoding.UTF8, "application/json") };
            }));

            var sigSvc = new CatalogSignatureService(pubPem, tempCache);
            var service = new CatalogService(http, cacheDir: tempCache, signatureService: sigSvc);

            // Bad signature must be skipped and never cached
            var badApps = await service.LoadShardAsync("b");
            Assert.Empty(badApps);
            Assert.False(File.Exists(Path.Combine(tempCache, "Shards", "b.json")));

            // Revision 2 succeeds
            mode = "rev2";
            var rev2Apps = await service.LoadShardAsync("a");
            Assert.Single(rev2Apps);

            // Rollback to revision 1 must be rejected
            mode = "rev1";
            var rev1Apps = await service.LoadShardAsync("a");
            // Either empty or only returns the verified rev2 cached copy, never AppV1!
            Assert.DoesNotContain(rev1Apps, a => a.Name == "AppV1");
        }
        finally
        {
            try { Directory.Delete(tempCache, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SanitizeShardKey_HandlesNonAsciiDevanagariAndTraversal()
    {
        Assert.Null(CatalogService.SanitizeShardKey("ओरियन"));
        Assert.Null(CatalogService.SanitizeShardKey("हिंदी"));
        Assert.Null(CatalogService.SanitizeShardKey("../evil"));
        Assert.Null(CatalogService.SanitizeShardKey("a/b"));
        Assert.Null(CatalogService.SanitizeShardKey("   "));
        Assert.Equal("app-1", CatalogService.SanitizeShardKey("App-1"));
        Assert.Equal("z", CatalogService.SanitizeShardKey("Z"));
    }

    [Fact]
    public void ValidateShardApps_EnforcesAllowedHostsFieldLimitsAndMaxEntries()
    {
        var items = new List<AppItem>
        {
            new() { Id = "ok-gh", Name = "GoodGH", RepoUrl = "https://github.com/org/repo" },
            new() { Id = "ok-gl", Name = "GoodGL", RepoUrl = "https://gitlab.com/org/repo" },
            new() { Id = "ok-cb", Name = "GoodCB", RepoUrl = "https://codeberg.org/org/repo" },
            new() { Id = "bad-host", Name = "Evil", RepoUrl = "https://evil.example.com/org/repo" },
            new() { Id = "bad-scheme", Name = "Insecure", RepoUrl = "http://github.com/org/repo" },
            new() { Id = "too-long", Name = new string('x', 130), RepoUrl = "https://github.com/org/repo" }
        };

        var validated = CatalogService.ValidateShardApps(items);
        Assert.Equal(3, validated.Count);
        Assert.Contains(validated, a => a.Id == "ok-gh");
        Assert.Contains(validated, a => a.Id == "ok-gl");
        Assert.Contains(validated, a => a.Id == "ok-cb");

        // Cap at MaxShardEntries (200)
        var many = Enumerable.Range(1, 250)
            .Select(i => new AppItem { Id = $"app-{i}", Name = $"App {i}", RepoUrl = "https://github.com/org/repo" });
        var capped = CatalogService.ValidateShardApps(many);
        Assert.Equal(CatalogService.MaxShardEntries, capped.Count);
    }

    [Fact]
    public void MergeShardApps_NeverOverridesExistingOrHiddenEntries()
    {
        var existing = new List<AppItem>
        {
            new() { Id = "app-1", Name = "AdminReplacedName", Platform = PlatformType.PC }
        };
        var hiddenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "hidden-1" };
        var shardApps = new List<AppItem>
        {
            new() { Id = "app-1", Name = "ShardOverrideAttempt", Platform = PlatformType.PC },
            new() { Id = "hidden-1", Name = "HiddenApp", Platform = PlatformType.PC },
            new() { Id = "new-1", Name = "NewShardApp", Platform = PlatformType.PC }
        };

        var added = CatalogService.MergeShardApps(existing, shardApps, hiddenIds);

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

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
