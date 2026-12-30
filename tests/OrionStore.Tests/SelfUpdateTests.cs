using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public class SelfUpdateTests
{
    [Fact]
    public async Task CheckForStoreUpdate_IgnoresDraftsAndPrereleases_AndRefusesMissingOrInvalidSignature()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubPem = ecdsa.ExportSubjectPublicKeyInfoPem();
        var sigSvc = new CatalogSignatureService(pubPem);
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        var assetName = $"OrionStore-2.0.0-{arch}-setup.exe";
        var sha = new string('a', 64);
        var checksumsBody = $"{sha}  {assetName}\n";
        var validSig = Convert.ToBase64String(
            ecdsa.SignData(Encoding.UTF8.GetBytes(checksumsBody), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

        // 1. Draft and prerelease must be ignored; stable release missing checksums must be refused
        var jsonMissingChecksums = $$"""
        [
          {"tag_name":"v9.9.9","draft":true,"prerelease":false,"assets":[]},
          {"tag_name":"v9.0.0-beta.1","draft":false,"prerelease":true,"assets":[]},
          {"tag_name":"v2.0.0","draft":false,"prerelease":false,"assets":[
            {"name":"{{assetName}}","browser_download_url":"https://github.com/o/r/releases/download/v2.0.0/{{assetName}}"}
          ]}
        ]
        """;

        var httpMissing = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(jsonMissingChecksums, Encoding.UTF8, "application/json") }));
        var svcMissing = new SelfUpdateService(httpMissing, sigSvc);
        var resMissing = await svcMissing.CheckForStoreUpdateAsync();
        Assert.False(resMissing.Available);
        Assert.Contains("missing", resMissing.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 2. Invalid signature must be refused
        var jsonWithChecksums = $$"""
        [
          {"tag_name":"v9.0.0-rc.1","draft":false,"prerelease":true,"assets":[]},
          {"tag_name":"v2.0.0","draft":false,"prerelease":false,"assets":[
            {"name":"{{assetName}}","browser_download_url":"https://github.com/o/r/releases/download/v2.0.0/{{assetName}}"},
            {"name":"checksums.sha256","browser_download_url":"https://github.com/o/r/releases/download/v2.0.0/checksums.sha256"},
            {"name":"checksums.sha256.sig","browser_download_url":"https://github.com/o/r/releases/download/v2.0.0/checksums.sha256.sig"}
          ]}
        ]
        """;

        bool sendBadSig = true;
        var httpSig = new HttpClient(new StubHandler(req =>
        {
            var u = req.RequestUri!.AbsolutePath;
            if (u.EndsWith("releases", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(jsonWithChecksums, Encoding.UTF8, "application/json") };
            if (u.EndsWith("checksums.sha256", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(checksumsBody, Encoding.UTF8, "text/plain") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sendBadSig ? "AAAA" : validSig, Encoding.UTF8, "text/plain") };
        }));

        var svc = new SelfUpdateService(httpSig, sigSvc);
        var resBad = await svc.CheckForStoreUpdateAsync();
        Assert.False(resBad.Available);
        Assert.Contains("invalid", resBad.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 3. Valid signed stable release succeeds (skipping v9.0.0-rc.1 prerelease)
        sendBadSig = false;
        var resGood = await svc.CheckForStoreUpdateAsync();
        Assert.True(resGood.Available);
        Assert.Equal("2.0.0", resGood.Version);
        Assert.True(resGood.IsChecksumVerified);
        Assert.Equal(sha, resGood.ExpectedSha256);
    }

    [Fact]
    public async Task CheckForStoreUpdate_IgnoresEqualAndLowerVersions()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var sigSvc = new CatalogSignatureService(ecdsa.ExportSubjectPublicKeyInfoPem());

        var probeSvc = new SelfUpdateService(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))), sigSvc);
        var current = probeSvc.CurrentStoreVersion;

        foreach (var candidate in new[] { current, "0.0.1" })
        {
            var json = $$"""[{"tag_name":"v{{candidate}}","draft":false,"prerelease":false,"assets":[]}]""";
            var http = new HttpClient(new StubHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }));
            var svc = new SelfUpdateService(http, sigSvc);
            var res = await svc.CheckForStoreUpdateAsync();
            Assert.False(res.Available);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
