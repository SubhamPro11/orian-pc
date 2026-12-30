using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public sealed class InstallSafetyTests : IDisposable
{
    private readonly string _tempDir;

    public InstallSafetyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OrionStoreSafetyTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void AuthenticodeService_ReturnsCouldNotVerify_ForUnreadableOrBundleOrZipFiles()
    {
        var nonPe = Path.Combine(_tempDir, "not-a-pe.exe");
        var zip = Path.Combine(_tempDir, "portable.zip");
        var bundle = Path.Combine(_tempDir, "app.msixbundle");
        File.WriteAllBytes(nonPe, Encoding.ASCII.GetBytes("not-a-pe-binary"));
        File.WriteAllBytes(zip, [0x50, 0x4B, 0x05, 0x06]);
        File.WriteAllBytes(bundle, [0x50, 0x4B, 0x05, 0x06]);

        var svc = new AuthenticodeService(_tempDir);

        var nonPeInfo = svc.InspectFile(nonPe, "app-nonpe");
        var zipInfo = svc.InspectFile(zip, "app-zip");
        var bundleInfo = svc.InspectFile(bundle, "app-bundle");

        Assert.Equal(SignatureStatus.CouldNotVerify, nonPeInfo.Status);
        Assert.Equal("Could not verify", nonPeInfo.StatusLabel);
        Assert.Equal(SignatureStatus.CouldNotVerify, zipInfo.Status);
        Assert.Equal(SignatureStatus.CouldNotVerify, bundleInfo.Status);
    }

    [Fact]
    public void AuthenticodeService_DetectsSignedRuntimeBinary_AndEvaluatesRenewalVsPublisherChange()
    {
        var signedDll = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "coreclr.dll");
        if (!File.Exists(signedDll)) return;

        var svc = new AuthenticodeService(_tempDir);
        var info = svc.InspectFile(signedDll, "test-runtime");

        Assert.Equal(SignatureStatus.SignedValid, info.Status);
        Assert.False(string.IsNullOrWhiteSpace(info.Publisher));
        Assert.False(string.IsNullOrWhiteSpace(info.Thumbprint));
        Assert.False(info.SignerChangedFromPrevious);

        // Normal renewal: same Publisher and same Issuer, new Thumbprint -> must NOT warn
        svc.RecordAcceptedSigner("test-renewal", new SignatureInfo
        {
            Thumbprint = "1111111111111111111111111111111111111111",
            Publisher = info.Publisher,
            Issuer = info.Issuer
        });
        var renewal = svc.EvaluateSignerChange("test-renewal", info.Publisher, info.Issuer, info.Thumbprint);
        Assert.False(renewal.Changed);

        // Publisher name changed -> MUST warn
        svc.RecordAcceptedSigner("test-pub-change", new SignatureInfo
        {
            Thumbprint = "2222222222222222222222222222222222222222",
            Publisher = "Original Indie Dev",
            Issuer = info.Issuer
        });
        var pubChanged = svc.EvaluateSignerChange("test-pub-change", "Different Publisher", info.Issuer, info.Thumbprint);
        Assert.True(pubChanged.Changed);
    }

    [Fact]
    public async Task VirusTotalService_HandlesNoKey_200Cache_404_429_AndHtml()
    {
        var creds = new FakeCreds(null);
        var noKeySvc = new VirusTotalService(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), creds, _tempDir);
        var noKey = await noKeySvc.LookupHashAsync("abcd");
        Assert.Equal(VirusTotalStatus.NoApiKey, noKey.Status);

        creds = new FakeCreds("vt-test-key");
        int calls = 0;
        var handler = new StubHandler(req =>
        {
            calls++;
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/knownhash"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"attributes":{"last_analysis_stats":{"malicious":0,"suspicious":1,"harmless":60,"undetected":10}}}}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.EndsWith("/unknownhash")) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url.EndsWith("/ratehash")) return new HttpResponseMessage((HttpStatusCode)429);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>blocked</html>", Encoding.UTF8, "text/html") };
        });

        var svc = new VirusTotalService(new HttpClient(handler), creds, _tempDir);

        var ok1 = await svc.LookupHashAsync("knownhash");
        var ok2 = await svc.LookupHashAsync("knownhash");
        Assert.Equal(VirusTotalStatus.Available, ok1.Status);
        Assert.Equal(1, ok1.SuspiciousCount);
        Assert.Equal(71, ok1.TotalEngines);
        Assert.True(ok2.FromCache);
        Assert.Equal(1, calls);

        var notFound = await svc.LookupHashAsync("unknownhash");
        Assert.Equal(VirusTotalStatus.NotScanned, notFound.Status);
        Assert.Contains("Not scanned", notFound.Summary);

        var limited = await svc.LookupHashAsync("ratehash");
        Assert.Equal(VirusTotalStatus.RateLimited, limited.Status);

        var html = await svc.LookupHashAsync("htmlhash");
        Assert.Equal(VirusTotalStatus.OfflineOrError, html.Status);
    }

    [Fact]
    public async Task InstallerService_InspectLocalFileAsync_NeverFailsWhenVtUnavailable()
    {
        var file = Path.Combine(_tempDir, "my-app-silent.exe");
        await File.WriteAllBytesAsync(file, Encoding.ASCII.GetBytes("MZ-local-test"));

        var vt = new VirusTotalService(
            new HttpClient(new StubHandler(_ => throw new HttpRequestException("offline"))),
            new FakeCreds("key"),
            _tempDir);
        var installer = new InstallerService(
            portableDbPath: Path.Combine(_tempDir, "portable.json"),
            authenticode: new AuthenticodeService(_tempDir),
            virusTotal: vt);

        var report = await installer.InspectLocalFileAsync(file, "local:my-app");
        Assert.Equal("my-app-silent.exe", report.FileName);
        Assert.Equal(SignatureStatus.CouldNotVerify, report.Signature.Status);
        Assert.Equal(VirusTotalStatus.OfflineOrError, report.VirusTotal?.Status);

        var prompt = InstallerService.FormatSafetyPrompt(report, PackageType.Exe, "MyApp", "Local");
        Assert.Contains("Could not verify", prompt);
        Assert.Contains(report.Sha256, prompt);
        Assert.Contains("not a guarantee of safety", prompt);
    }

    [Fact]
    public async Task InstallerService_AbortsIfFileChangesBetweenInspectionAndLaunch()
    {
        var file = Path.Combine(_tempDir, "swap-target.zip");
        await File.WriteAllBytesAsync(file, [0x50, 0x4B, 0x05, 0x06, 0x00]);

        var installer = new InstallerService(
            portableDbPath: Path.Combine(_tempDir, "portable.json"),
            authenticode: new AuthenticodeService(_tempDir));

        var item = new DownloadItem
        {
            AppId = "swap-app",
            AppName = "SwapApp",
            Version = "1.0",
            FileName = "swap-target.zip",
            LocalFilePath = file,
            PackageType = PackageType.Zip
        };

        var result = await installer.InstallAsync(item, _tempDir, async (_, _) =>
        {
            // Simulate TOCTOU file swap while confirmation dialog is open
            await File.WriteAllBytesAsync(file, [0xDE, 0xAD, 0xBE, 0xEF]);
            return true;
        });

        Assert.False(result);
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal("File modified", item.StatusDetail);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FakeCreds(string? vtKey) : ICredentialService
    {
        public string? GetGitHubToken() => null;
        public void SaveGitHubToken(string token) { }
        public void ClearGitHubToken() { }
        public string? GetAdminToken() => null;
        public void SaveAdminToken(string token) { }
        public void ClearAdminToken() { }
        public string? GetVirusTotalApiKey() => vtKey;
        public void SaveVirusTotalApiKey(string apiKey) { }
        public void ClearVirusTotalApiKey() { }
    }
}
