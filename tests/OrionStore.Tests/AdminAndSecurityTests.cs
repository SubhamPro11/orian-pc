using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public sealed class AdminAndSecurityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ECDsa _testKey;
    private readonly string _publicKeyPem;

    public AdminAndSecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OrionStoreSecurityTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _testKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _publicKeyPem = _testKey.ExportSubjectPublicKeyInfoPem();
    }

    public void Dispose()
    {
        _testKey.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private string SignManifest(long revision, string appsJson, string configJson)
    {
        var publishedAt = "2026-12-12T00:00:00Z";
        var appsHash = CatalogSignatureService.ComputeSha256Hex(appsJson);
        var cfgHash = CatalogSignatureService.ComputeSha256Hex(configJson);
        var canonical = CatalogSignatureService.BuildCanonicalPayload(revision, publishedAt, appsHash, cfgHash);
        var sigBytes = _testKey.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        return JsonSerializer.Serialize(new CatalogSignatureManifest
        {
            Revision = revision,
            PublishedAt = publishedAt,
            Algorithm = "ECDSA-P256-SHA256",
            AppsSha256 = appsHash,
            ConfigSha256 = cfgHash,
            Signature = Convert.ToBase64String(sigBytes)
        });
    }

    [Fact]
    public void VerifyCatalog_AcceptsValidSignature_AndRejectsBadSignatureOrTampering()
    {
        var sigSvc = new CatalogSignatureService(_publicKeyPem, _tempDir);
        var appsJson = """[{"id":"vencord","name":"Vencord","platform":"PC"}]""";
        var cfgJson = """{"maintenanceMode":false}""";
        var manifest = SignManifest(1, appsJson, cfgJson);

        var ok = sigSvc.VerifyCatalog(appsJson, cfgJson, manifest);
        Assert.True(ok.IsValid);
        Assert.Equal(1, sigSvc.GetLastVerifiedRevision());

        // Tampered apps JSON
        var tampered = sigSvc.VerifyCatalog("""[{"id":"evil","name":"Evil","platform":"PC"}]""", cfgJson, manifest);
        Assert.False(tampered.IsValid);

        // Forged signature
        var badSigManifest = manifest.Replace("\"Signature\":\"", "\"Signature\":\"AAAA");
        var forged = sigSvc.VerifyCatalog(appsJson, cfgJson, badSigManifest);
        Assert.False(forged.IsValid);
    }

    [Fact]
    public void VerifyCatalog_RejectsRollbackToOlderRevision()
    {
        var sigSvc = new CatalogSignatureService(_publicKeyPem, _tempDir);
        var appsJson = """[{"id":"vencord","name":"Vencord","platform":"PC"}]""";
        var cfgJson = """{"maintenanceMode":false}""";

        var rev5 = SignManifest(5, appsJson, cfgJson);
        Assert.True(sigSvc.VerifyCatalog(appsJson, cfgJson, rev5).IsValid);
        Assert.Equal(5, sigSvc.GetLastVerifiedRevision());

        var rev4 = SignManifest(4, appsJson, cfgJson);
        var rollback = sigSvc.VerifyCatalog(appsJson, cfgJson, rev4);
        Assert.False(rollback.IsValid);
        Assert.True(rollback.IsRollback);
    }

    [Fact]
    public async Task OfflineCatalog_UsesVerifiedCache_AndRejectsTamperedAdminCache()
    {
        var cacheDir = Path.Combine(_tempDir, "cache");
        Directory.CreateDirectory(cacheDir);
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "cached_apps.json"),
            """[{"id":"base-app","name":"Base App","platform":"PC"}]""");
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "cached_config.json"), "{}");

        var adminApps = """[{"id":"admin-app","name":"Admin App","platform":"PC"}]""";
        var adminCfg = """{"minStoreVersion":"0.0.9"}""";
        var sigManifest = SignManifest(2, adminApps, adminCfg);

        await File.WriteAllTextAsync(Path.Combine(cacheDir, "admin_apps.json"), adminApps);
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "admin_config.json"), adminCfg);
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "admin_catalog.sig.json"), sigManifest);

        var sigSvc = new CatalogSignatureService(_publicKeyPem, _tempDir);
        var offlineHandler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var catalogSvc = new CatalogService(new HttpClient(offlineHandler), cacheDir: cacheDir, signatureService: sigSvc);

        var cached = await catalogSvc.LoadCachedCatalogAsync();
        Assert.NotNull(cached);
        Assert.Equal(2, cached!.Apps.Count);
        Assert.Equal("0.0.9", cached.Config?.MinStoreVersion);

        // Tamper with admin_apps.json on disk -> must be rejected
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "admin_apps.json"),
            """[{"id":"tampered","name":"Tampered","platform":"PC"}]""");
        var afterTamper = await catalogSvc.LoadCachedCatalogAsync();
        Assert.NotNull(afterTamper);
        Assert.Single(afterTamper!.Apps);
        Assert.Equal("base-app", afterTamper.Apps[0].Id);
    }

    [Fact]
    public async Task NonAdminUser_IsDeniedAccessAndCannotPublish()
    {
        var creds = new InMemoryCredentialService("user-token");
        bool commitAttempted = false;

        var handler = new StubHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/user")
                return JsonResp("""{"login":"readonly-user"}""");
            if (url == "https://api.github.com/repos/SubhamPro11/orian-pc")
                return JsonResp("""{"permissions":{"pull":true,"push":false,"admin":false}}""");

            commitAttempted = true;
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        });

        var http = new HttpClient(handler);
        var auth = new GitHubAuthService(http, creds);
        var publish = new AdminPublishService(http, creds, auth);

        var state = await auth.CheckAdminAccessAsync("SubhamPro11/orian-pc");
        Assert.True(state.IsSignedIn);
        Assert.False(state.HasWriteAccess);

        var (ok, _, err) = await publish.PublishCatalogAsync("SubhamPro11/orian-pc", "[]", "{}", "test");
        Assert.False(ok);
        Assert.False(commitAttempted);
        Assert.Contains("write permission", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SelfUpdate_RejectsUnsignedOrChecksumMismatch()
    {
        var sigSvc = new CatalogSignatureService(_publicKeyPem, _tempDir);
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("installer-bytes"))
        });
        var updater = new SelfUpdateService(new HttpClient(handler), sigSvc, Path.Combine(_tempDir, "updates"));

        var unsigned = await updater.DownloadAndVerifyUpdateAsync(new SelfUpdateInfo
        {
            Available = true,
            Version = "9.9.9",
            AssetName = "OrionStore-setup.exe",
            DownloadUrl = "https://example.com/setup.exe",
            ExpectedSha256 = "0000",
            IsChecksumVerified = false
        });
        Assert.False(unsigned.Success);

        var badHash = await updater.DownloadAndVerifyUpdateAsync(new SelfUpdateInfo
        {
            Available = true,
            Version = "9.9.9",
            AssetName = "OrionStore-setup.exe",
            DownloadUrl = "https://example.com/setup.exe",
            ExpectedSha256 = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
            IsChecksumVerified = true
        });
        Assert.False(badHash.Success);
        Assert.Contains("checksum", badHash.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpResponseMessage JsonResp(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class InMemoryCredentialService(string? adminToken) : ICredentialService
    {
        private string? _adminToken = adminToken;
        public string? GetGitHubToken() => null;
        public void SaveGitHubToken(string token) { }
        public void ClearGitHubToken() { }
        public string? GetAdminToken() => _adminToken;
        public void SaveAdminToken(string token) => _adminToken = token;
        public void ClearAdminToken() => _adminToken = null;
        public string? GetVirusTotalApiKey() => null;
        public void SaveVirusTotalApiKey(string apiKey) { }
        public void ClearVirusTotalApiKey() { }
    }
}
