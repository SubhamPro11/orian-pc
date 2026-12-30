using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrionStore.Models;

namespace OrionStore.Services;

public interface ISelfUpdateService
{
    string CurrentStoreVersion { get; }
    Task<SelfUpdateInfo> CheckForStoreUpdateAsync(string ownerRepo = "SubhamPro11/orian-pc", CancellationToken ct = default);
    Task<(bool Success, string? LocalPath, string? ErrorMessage)> DownloadAndVerifyUpdateAsync(SelfUpdateInfo update, CancellationToken ct = default);
}

public sealed class SelfUpdateService : ISelfUpdateService
{
    private readonly HttpClient _http;
    private readonly ICatalogSignatureService _signatureService;
    private readonly string _updateDir;

    public SelfUpdateService(HttpClient http, ICatalogSignatureService signatureService, string? updateDir = null)
    {
        _http = http;
        _signatureService = signatureService;
        _updateDir = updateDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "SelfUpdates");
    }

    public string CurrentStoreVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";
        }
    }

    public async Task<SelfUpdateInfo> CheckForStoreUpdateAsync(string ownerRepo = "SubhamPro11/orian-pc", CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{ownerRepo}/releases?per_page=15");
            req.Headers.UserAgent.ParseAdd("OrionStore-PC/1.0");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new SelfUpdateInfo { Available = false, ErrorMessage = $"Release check failed ({(int)resp.StatusCode})." };
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return new SelfUpdateInfo { Available = false };

            JsonElement? latestStable = null;
            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                bool isDraft = rel.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True;
                bool isPre = rel.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;
                if (!isDraft && !isPre)
                {
                    latestStable = rel;
                    break;
                }
            }

            if (latestStable is not { } latest)
                return new SelfUpdateInfo { Available = false };

            var tag = latest.TryGetProperty("tag_name", out var t) ? t.GetString()?.TrimStart('v', 'V') ?? "0.0.0" : "0.0.0";
            var htmlUrl = latest.TryGetProperty("html_url", out var h) ? h.GetString() : null;

            if (!VersionService.IsNewer(tag, CurrentStoreVersion))
                return new SelfUpdateInfo { Available = false, Version = tag };

            var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
            string? assetName = null;
            string? assetUrl = null;
            string? checksumsUrl = null;
            string? checksumsSigUrl = null;

            if (latest.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    var url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? string.Empty : string.Empty;

                    if (name.Contains(arch, StringComparison.OrdinalIgnoreCase) &&
                        (name.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (assetName == null || name.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            assetName = name;
                            assetUrl = url;
                        }
                    }
                    else if (name.Equals("checksums.sha256", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumsUrl = url;
                    }
                    else if (name.Equals("checksums.sha256.sig", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumsSigUrl = url;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(assetName) || string.IsNullOrWhiteSpace(assetUrl))
            {
                return new SelfUpdateInfo { Available = false, ErrorMessage = $"No installer asset found for {arch}." };
            }

            if (string.IsNullOrWhiteSpace(checksumsUrl) || string.IsNullOrWhiteSpace(checksumsSigUrl))
            {
                return new SelfUpdateInfo { Available = false, ErrorMessage = "Release is missing signed checksum files." };
            }

            var checksumBytes = await _http.GetByteArrayAsync(checksumsUrl, ct);
            var sigText = await _http.GetStringAsync(checksumsSigUrl, ct);
            bool sigVerified = _signatureService.VerifyDetachedSignature(checksumBytes, sigText);
            string? expectedSha256 = sigVerified
                ? ParseChecksumForAsset(Encoding.UTF8.GetString(checksumBytes), assetName)
                : null;

            if (!sigVerified || string.IsNullOrWhiteSpace(expectedSha256))
            {
                return new SelfUpdateInfo { Available = false, ErrorMessage = "Release checksum signature is invalid or asset checksum is missing." };
            }

            return new SelfUpdateInfo
            {
                Available = true,
                Version = tag,
                AssetName = assetName,
                DownloadUrl = assetUrl,
                ExpectedSha256 = expectedSha256,
                IsChecksumVerified = true,
                ReleaseNotesUrl = htmlUrl
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new SelfUpdateInfo { Available = false, ErrorMessage = ex.Message };
        }
    }

    public async Task<(bool Success, string? LocalPath, string? ErrorMessage)> DownloadAndVerifyUpdateAsync(
        SelfUpdateInfo update,
        CancellationToken ct = default)
    {
        if (!update.IsChecksumVerified || string.IsNullOrWhiteSpace(update.ExpectedSha256))
        {
            return (false, null, "Store update refused: release lacks a valid ECDSA-signed checksum.");
        }

        try
        {
            Directory.CreateDirectory(_updateDir);
            var safePath = PathSecurity.ResolveConfinedPath(_updateDir, update.AssetName);
            var bytes = await _http.GetByteArrayAsync(update.DownloadUrl, ct);

            var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(actualHash, update.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return (false, null, "Downloaded store installer failed SHA-256 checksum verification.");
            }

            await File.WriteAllBytesAsync(safePath, bytes, ct);
            return (true, safePath, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null, ex.Message);
        }
    }

    public static string? ParseChecksumForAsset(string checksumsText, string assetName)
    {
        foreach (var raw in checksumsText.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = raw.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1].TrimStart('*').Equals(assetName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0].Trim();
            }
        }
        return null;
    }
}
