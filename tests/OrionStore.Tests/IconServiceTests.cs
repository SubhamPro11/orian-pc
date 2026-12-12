using System.Net;
using System.Text;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public sealed class IconServiceTests : IDisposable
{
    private static readonly byte[] ValidPngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
    private static readonly byte[] ValidIcoBytes = [0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x10, 0x10];

    private readonly string _tempDir;

    public IconServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OrionStoreIconTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task ResolveIconPathAsync_FollowsPriorityOrder_CatalogFirst_ThenCachesOnDisk()
    {
        var requestedUrls = new List<string>();
        var handler = new StubHandler(req =>
        {
            requestedUrls.Add(req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(ValidPngBytes)
            };
        });

        var svc = new IconService(new HttpClient(handler), cacheDir: _tempDir);
        var reqModel = new IconRequest(
            CacheKey: "app:vencord",
            CatalogIconUrl: "https://example.com/catalog.png",
            WinGetIconUrl: "https://example.com/winget.png",
            GitHubOwner: "Vendicated");

        var firstPath = await svc.ResolveIconPathAsync(reqModel);
        var secondPath = await svc.ResolveIconPathAsync(reqModel);

        Assert.NotNull(firstPath);
        Assert.True(File.Exists(firstPath));
        Assert.Equal(firstPath, secondPath);
        Assert.Single(requestedUrls);
        Assert.Equal("https://example.com/catalog.png", requestedUrls[0]);
    }

    [Fact]
    public async Task ResolveIconPathAsync_FallsBackToWinGet_ThenLocalIcon_ThenGitHubAvatar()
    {
        var requestedUrls = new List<string>();
        var handler = new StubHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            requestedUrls.Add(url);
            if (url.Contains("github.com/octocat.png"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ValidPngBytes) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var svc = new IconService(new HttpClient(handler), cacheDir: _tempDir);
        var path = await svc.ResolveIconPathAsync(new IconRequest(
            CacheKey: "app:demo",
            CatalogIconUrl: "https://example.com/missing.png",
            WinGetIconUrl: "https://example.com/winget-missing.png",
            ExecutablePath: null,
            GitHubOwner: "octocat"));

        Assert.NotNull(path);
        Assert.Equal(3, requestedUrls.Count);
        Assert.Equal("https://example.com/missing.png", requestedUrls[0]);
        Assert.Equal("https://example.com/winget-missing.png", requestedUrls[1]);
        Assert.Contains("github.com/octocat.png", requestedUrls[2]);
    }

    [Fact]
    public async Task ResolveIconPathAsync_UsesLocalIcoFile_BeforeGitHubAvatar()
    {
        var localIco = Path.Combine(_tempDir, "local_app.ico");
        await File.WriteAllBytesAsync(localIco, ValidIcoBytes);

        var requestedUrls = new List<string>();
        var handler = new StubHandler(req =>
        {
            requestedUrls.Add(req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ValidPngBytes) };
        });

        var svc = new IconService(new HttpClient(handler), cacheDir: Path.Combine(_tempDir, "cache"));
        var path = await svc.ResolveIconPathAsync(new IconRequest(
            CacheKey: "app:local",
            ExecutablePath: localIco,
            GitHubOwner: "octocat"));

        Assert.NotNull(path);
        Assert.EndsWith(".ico", path);
        Assert.Empty(requestedUrls);
    }

    [Fact]
    public async Task ResolveIconPathAsync_RejectsOversizedIcon_AndNonImageHtml()
    {
        var oversized = new byte[IconService.MaxIconBytes + 128];
        Array.Copy(ValidPngBytes, oversized, ValidPngBytes.Length);

        var handler = new StubHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("huge.png"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(oversized) };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>Not Found</html>", Encoding.UTF8, "text/html")
            };
        });

        var svc = new IconService(new HttpClient(handler), cacheDir: _tempDir);
        var path = await svc.ResolveIconPathAsync(new IconRequest(
            CacheKey: "app:bad",
            CatalogIconUrl: "https://example.com/huge.png",
            WinGetIconUrl: "https://example.com/html.png"));

        Assert.Null(path);
    }

    [Theory]
    [InlineData("Vencord", "VE")]
    [InlineData("Flow Launcher", "FL")]
    [InlineData("7-Zip", "7Z")]
    [InlineData("X", "X")]
    [InlineData("", "?")]
    public void GetMonogram_ReturnsExpectedInitials(string name, string expected)
    {
        var svc = new IconService(new HttpClient(), cacheDir: _tempDir);
        Assert.Equal(expected, svc.GetMonogram(name));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
