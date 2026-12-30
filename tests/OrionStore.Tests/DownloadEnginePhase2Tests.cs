using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public sealed class DownloadEnginePhase2Tests : IDisposable
{
    private readonly string _tempDir;

    public DownloadEnginePhase2Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OrionStoreDlPhase2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static byte[] MakePayload(int size, byte seed = 0x2A)
    {
        var data = new byte[size];
        for (int i = 0; i < size; i++) data[i] = (byte)((i + seed) % 251);
        return data;
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    [Fact]
    public async Task MultiPartDownload_ResumesAfterCrash_AndVerifiesFinalChecksum()
    {
        var payload = MakePayload(8192);
        var sha = Sha256Hex(payload);
        var rangeRequests = new List<string>();

        var handler = new RangeStubHandler(payload, etag: "\"v1\"", supportsRanges: true, onRange: r => rangeRequests.Add(r));
        var fileName = "installer.exe";

        // Simulate crash after part 0 and part 1 completed on disk
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, $"{fileName}.part.0"), payload[..2048]);
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, $"{fileName}.part.1"), payload[2048..4096]);
        var meta = new DownloadResumeMetadata
        {
            Url = "https://example.com/installer.exe",
            TotalBytes = payload.Length,
            ETag = "\"v1\"",
            Parts =
            [
                new DownloadPartState { Index = 0, Start = 0, End = 2047, Downloaded = 2048, Completed = true },
                new DownloadPartState { Index = 1, Start = 2048, End = 4095, Downloaded = 2048, Completed = true },
                new DownloadPartState { Index = 2, Start = 4096, End = 6143, Downloaded = 0, Completed = false },
                new DownloadPartState { Index = 3, Start = 6144, End = 8191, Downloaded = 0, Completed = false }
            ]
        };
        await File.WriteAllTextAsync(Path.Combine(_tempDir, $"{fileName}.parts.json"), JsonSerializer.Serialize(meta));

        // Fresh DownloadService instance simulating restart
        var svc = new DownloadService(new HttpClient(handler), _tempDir, new DownloadOptions { MaxParts = 4 }, minSplitBytes: 1024);
        var app = new AppItem { Id = "test", Name = "Test", Platform = PlatformType.PC };
        var variant = new AppVariant { Url = "https://example.com/installer.exe", FileName = fileName, Sha256 = sha, PackageType = PackageType.Exe };

        var item = await svc.EnqueueAsync(app, variant);

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(payload, await File.ReadAllBytesAsync(item.LocalFilePath));
        // Only parts 2 and 3 should have been fetched after restart
        Assert.Equal(2, rangeRequests.Count);
        Assert.DoesNotContain(rangeRequests, r => r.StartsWith("bytes=0-", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(_tempDir, $"{fileName}.parts.json")));
    }

    [Fact]
    public async Task ServerWithoutRanges_FallsBackToSingleStream()
    {
        var payload = MakePayload(4096, seed: 7);
        var sha = Sha256Hex(payload);
        var handler = new RangeStubHandler(payload, etag: null, supportsRanges: false);

        var svc = new DownloadService(new HttpClient(handler), _tempDir, new DownloadOptions { MaxParts = 4 }, minSplitBytes: 512);
        var app = new AppItem { Id = "noranges", Name = "NoRanges", Platform = PlatformType.PC };
        var variant = new AppVariant { Url = "https://example.com/app.msi", FileName = "app.msi", Sha256 = sha, PackageType = PackageType.Msi };

        var item = await svc.EnqueueAsync(app, variant);

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(payload, await File.ReadAllBytesAsync(item.LocalFilePath));
        Assert.False(File.Exists(Path.Combine(_tempDir, "app.msi.part.0")));
    }

    [Fact]
    public async Task ChangedFileOnServer_DiscardsStalePartsAndRestartsCleanly()
    {
        var oldPayload = MakePayload(4096, seed: 1);
        var newPayload = MakePayload(4096, seed: 99);
        var newSha = Sha256Hex(newPayload);

        // Stale part 0 from v1
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "changed.exe.part.0"), oldPayload[..1024]);
        var oldMeta = new DownloadResumeMetadata
        {
            Url = "https://example.com/changed.exe",
            TotalBytes = oldPayload.Length,
            ETag = "\"v1\"",
            Parts = [new DownloadPartState { Index = 0, Start = 0, End = 1023, Downloaded = 1024, Completed = true }]
        };
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "changed.exe.parts.json"), JsonSerializer.Serialize(oldMeta));

        var handler = new RangeStubHandler(newPayload, etag: "\"v2\"", supportsRanges: true);
        var svc = new DownloadService(new HttpClient(handler), _tempDir, new DownloadOptions { MaxParts = 4 }, minSplitBytes: 1024);
        var app = new AppItem { Id = "changed", Name = "Changed", Platform = PlatformType.PC };
        var variant = new AppVariant { Url = "https://example.com/changed.exe", FileName = "changed.exe", Sha256 = newSha, PackageType = PackageType.Exe };

        var item = await svc.EnqueueAsync(app, variant);

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(newPayload, await File.ReadAllBytesAsync(item.LocalFilePath));
    }

    [Fact]
    public async Task DiskFull_FailsWithPlainMessage()
    {
        var handler = new ThrowingHandler(new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)));
        var svc = new DownloadService(new HttpClient(handler), _tempDir);
        var app = new AppItem { Id = "full", Name = "Full", Platform = PlatformType.PC };
        var variant = new AppVariant { Url = "https://example.com/big.exe", FileName = "big.exe", PackageType = PackageType.Exe };

        var item = await svc.EnqueueAsync(app, variant);

        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal("Disk full", item.StatusDetail);
        Assert.Contains("disk space", item.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BadChecksum_MarksFailedAndRemovesFile()
    {
        var payload = MakePayload(4096, seed: 5);
        var handler = new RangeStubHandler(payload, etag: "\"v1\"", supportsRanges: true);
        var svc = new DownloadService(new HttpClient(handler), _tempDir, new DownloadOptions { MaxParts = 4 }, minSplitBytes: 1024);
        var app = new AppItem { Id = "bad", Name = "Bad", Platform = PlatformType.PC };
        var variant = new AppVariant
        {
            Url = "https://example.com/bad.exe",
            FileName = "bad.exe",
            Sha256 = "0000000000000000000000000000000000000000000000000000000000000000",
            PackageType = PackageType.Exe
        };

        var item = await svc.EnqueueAsync(app, variant);

        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal("Checksum mismatch", item.StatusDetail);
        Assert.False(File.Exists(item.LocalFilePath));
    }

    [Fact]
    public void ParseDnsJson_FiltersSinkholeAndLoopbackAddresses()
    {
        var json = """
        {
          "Answer": [
            { "name": "raw.githubusercontent.com", "type": 1, "data": "0.0.0.0" },
            { "name": "raw.githubusercontent.com", "type": 1, "data": "127.0.0.1" },
            { "name": "raw.githubusercontent.com", "type": 1, "data": "185.199.108.133" }
          ]
        }
        """;

        var ips = DnsOverHttpsService.ParseDnsJson(json);
        var ip = Assert.Single(ips);
        Assert.Equal("185.199.108.133", ip.ToString());
    }

    [Fact]
    public async Task PartRequestReturning200_DiscardsPartAndFallsBackToSingleStream()
    {
        var payload = MakePayload(4096, seed: 12);
        var sha = Sha256Hex(payload);
        var sawIfRange = false;

        var handler = new Return200OnRangeHandler(payload, "\"etag-200\"", () => sawIfRange = true);
        var svc = new DownloadService(new HttpClient(handler), _tempDir, new DownloadOptions { MaxParts = 4 }, minSplitBytes: 1024);
        var app = new AppItem { Id = "fallback200", Name = "Fallback200", Platform = PlatformType.PC };
        var variant = new AppVariant { Url = "https://example.com/fallback.exe", FileName = "fallback.exe", Sha256 = sha, PackageType = PackageType.Exe };

        var item = await svc.EnqueueAsync(app, variant);

        Assert.True(sawIfRange);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(payload, await File.ReadAllBytesAsync(item.LocalFilePath));
        Assert.False(File.Exists(Path.Combine(_tempDir, "fallback.exe.part.0")));
    }

    [Fact]
    public async Task TamperedPartsJson_RestartsCleanlyFromScratch()
    {
        var payload = MakePayload(4096, seed: 33);
        var sha = Sha256Hex(payload);

        // Tampered .parts.json: 5 parts (> max 4) and overlapping offsets
        var tamperedMeta = new DownloadResumeMetadata
        {
            Url = "https://example.com/tampered.exe",
            TotalBytes = payload.Length,
            ETag = "\"v1\"",
            Parts =
            [
                new DownloadPartState { Index = 0, Start = 0, End = 2000, Downloaded = 2001, Completed = true },
                new DownloadPartState { Index = 1, Start = 500, End = 1500, Downloaded = 0, Completed = false },
                new DownloadPartState { Index = 2, Start = 1501, End = 2500, Downloaded = 0, Completed = false },
                new DownloadPartState { Index = 3, Start = 2501, End = 3500, Downloaded = 0, Completed = false },
                new DownloadPartState { Index = 4, Start = 3501, End = 4095, Downloaded = 0, Completed = false }
            ]
        };
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "tampered.exe.parts.json"), JsonSerializer.Serialize(tamperedMeta));

        var handler = new RangeStubHandler(payload, etag: "\"v1\"", supportsRanges: true);
        var svc = new DownloadService(new HttpClient(handler), _tempDir, new DownloadOptions { MaxParts = 4 }, minSplitBytes: 1024);
        var app = new AppItem { Id = "tampered", Name = "Tampered", Platform = PlatformType.PC };
        var variant = new AppVariant { Url = "https://example.com/tampered.exe", FileName = "tampered.exe", Sha256 = sha, PackageType = PackageType.Exe };

        var item = await svc.EnqueueAsync(app, variant);

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(payload, await File.ReadAllBytesAsync(item.LocalFilePath));
    }

    [Fact]
    public async Task ExpiredSignedRedirectLink_FailsWithPlainMessage()
    {
        var handler = new StatusHandler(HttpStatusCode.Forbidden);
        var svc = new DownloadService(new HttpClient(handler), _tempDir);
        var app = new AppItem { Id = "expired", Name = "Expired", Platform = PlatformType.PC };
        var variant = new AppVariant { Url = "https://github.com/owner/repo/releases/download/v1/app.exe", FileName = "app.exe", PackageType = PackageType.Exe };

        var item = await svc.EnqueueAsync(app, variant);

        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal("Link expired", item.StatusDetail);
        Assert.Contains("expired", item.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DohConnectCallback_ValidatesTlsCertificateAgainstOriginalHostName()
    {
        using var rsa = RSA.Create(2048);
        var certReq = new CertificateRequest("CN=wrong.example.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("wrong.example.test");
        certReq.CertificateExtensions.Add(san.Build());
        using var ephemeralCert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var wrongCert = X509CertificateLoader.LoadPkcs12(ephemeralCert.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            using var ssl = new SslStream(tcp.GetStream(), false);
            try
            {
                await ssl.AuthenticateAsServerAsync(wrongCert, false, SslProtocols.Tls12 | SslProtocols.Tls13, false);
            }
            catch
            {
                // Expected when client rejects mismatched certificate
            }
        });

        var doh = new StubDohService([IPAddress.Loopback]);
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (ctx, token) =>
            {
                var ips = await doh.ResolveAsync(ctx.DnsEndPoint.Host, preferDoh: true, token);
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(ips, ctx.DnsEndPoint.Port, token);
                return new NetworkStream(socket, ownsSocket: true);
            }
        };

        using var client = new HttpClient(handler);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync($"https://expected.example.test:{port}/test.exe"));

        Assert.IsAssignableFrom<AuthenticationException>(ex.InnerException);
        await serverTask;
    }

    private sealed class Return200OnRangeHandler(byte[] payload, string etag, Action onIfRange) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Headers.AcceptRanges.Add("bytes");
                head.Headers.ETag = new EntityTagHeaderValue(etag);
                head.Content.Headers.ContentLength = payload.Length;
                return Task.FromResult(head);
            }

            if (request.Headers.IfRange != null) onIfRange();

            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            resp.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(resp);
        }
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    private sealed class StubDohService(IPAddress[] ips) : IDnsOverHttpsService
    {
        public Task<IPAddress[]> ResolveAsync(string host, bool preferDoh, CancellationToken ct = default) => Task.FromResult(ips);
        public Task<IPAddress[]> QueryDohAsync(string host, CancellationToken ct = default) => Task.FromResult(ips);
        public Task<ConnectionTestResult> RunConnectionTestAsync(CancellationToken ct = default) =>
            Task.FromResult(new ConnectionTestResult { Success = true });
    }

    private sealed class RangeStubHandler(
        byte[] payload,
        string? etag,
        bool supportsRanges,
        Action<string>? onRange = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([])
                };
                if (supportsRanges) head.Headers.AcceptRanges.Add("bytes");
                if (etag != null) head.Headers.ETag = new EntityTagHeaderValue(etag);
                head.Content.Headers.ContentLength = payload.Length;
                return Task.FromResult(head);
            }

            if (supportsRanges && request.Headers.Range != null)
            {
                var range = request.Headers.Range.Ranges.First();
                var from = (int)(range.From ?? 0);
                var to = (int)(range.To ?? payload.Length - 1);
                onRange?.Invoke($"bytes={from}-{to}");
                var slice = payload[from..(to + 1)];
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice)
                };
                partial.Content.Headers.ContentLength = slice.Length;
                partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, payload.Length);
                if (etag != null) partial.Headers.ETag = new EntityTagHeaderValue(etag);
                return Task.FromResult(partial);
            }

            var full = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            full.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(full);
        }
    }

    private sealed class ThrowingHandler(Exception ex) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Method == HttpMethod.Head
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
                : Task.FromException<HttpResponseMessage>(ex);
    }
}
