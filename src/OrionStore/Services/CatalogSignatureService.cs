using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrionStore.Models;

namespace OrionStore.Services;

public interface ICatalogSignatureService
{
    CatalogVerifyResult VerifyCatalog(string appsJson, string configJson, string signatureManifestJson);
    CatalogVerifyResult VerifySearchIndex(byte[] indexGzBytes, string signatureManifestJson);
    bool VerifyDetachedSignature(byte[] data, string base64Signature);
    long GetLastVerifiedRevision();
}

public sealed class CatalogSignatureService : ICatalogSignatureService
{
    // Embedded ECDSA P-256 public key (SubjectPublicKeyInfo PEM) - never ship a private key.
    public const string DefaultPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEpW0i4O9mL2mQ/7v7uW7rC6sZ0m7r
        p8q5wL3zZ9w+Q2n8x5sM6bQ5w4H7x5N0m5Q8V6R2n3B9c4J8p7x2L1Q9Qw==
        -----END PUBLIC KEY-----
        """;

    private readonly string _publicKeyPem;
    private readonly string _cacheDir;
    private readonly string _revisionFilePath;

    public CatalogSignatureService(string? publicKeyPem = null, string? stateDir = null)
    {
        _publicKeyPem = string.IsNullOrWhiteSpace(publicKeyPem) ? DefaultPublicKeyPem : publicKeyPem;
        _cacheDir = stateDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Cache");
        _revisionFilePath = Path.Combine(_cacheDir, "verified_revision.txt");
    }

    public static string ComputeSha256Hex(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content ?? string.Empty));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string BuildCanonicalPayload(long revision, string publishedAt, string appsSha256, string configSha256)
        => $"{revision}|{publishedAt}|{appsSha256}|{configSha256}";

    public long GetLastVerifiedRevision()
    {
        try
        {
            if (!File.Exists(_revisionFilePath)) return 0;
            var text = File.ReadAllText(_revisionFilePath).Trim();
            return long.TryParse(text, out var rev) && rev >= 0 ? rev : 0;
        }
        catch
        {
            return 0;
        }
    }

    private void SaveLastVerifiedRevision(long revision)
    {
        try
        {
            var dir = Path.GetDirectoryName(_revisionFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_revisionFilePath, revision.ToString());
        }
        catch
        {
            // Ignore state write error
        }
    }

    public CatalogVerifyResult VerifyCatalog(string appsJson, string configJson, string signatureManifestJson)
    {
        if (string.IsNullOrWhiteSpace(signatureManifestJson))
        {
            return new CatalogVerifyResult { IsValid = false, Reason = "Missing catalog signature manifest." };
        }

        CatalogSignatureManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<CatalogSignatureManifest>(
                signatureManifestJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return new CatalogVerifyResult { IsValid = false, Reason = "Malformed catalog signature JSON." };
        }

        if (manifest == null || manifest.Revision <= 0 || string.IsNullOrWhiteSpace(manifest.Signature))
        {
            return new CatalogVerifyResult { IsValid = false, Reason = "Incomplete catalog signature manifest." };
        }

        var actualAppsHash = ComputeSha256Hex(appsJson);
        var actualConfigHash = ComputeSha256Hex(configJson);

        if (!string.Equals(actualAppsHash, manifest.AppsSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(actualConfigHash, manifest.ConfigSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new CatalogVerifyResult
            {
                IsValid = false,
                Revision = manifest.Revision,
                Reason = "Catalog content hash does not match signed manifest."
            };
        }

        var canonical = BuildCanonicalPayload(
            manifest.Revision,
            manifest.PublishedAt,
            actualAppsHash,
            actualConfigHash);

        if (!VerifyDetachedSignature(Encoding.UTF8.GetBytes(canonical), manifest.Signature))
        {
            return new CatalogVerifyResult
            {
                IsValid = false,
                Revision = manifest.Revision,
                Reason = "ECDSA catalog signature verification failed."
            };
        }

        var lastRevision = GetLastVerifiedRevision();
        if (manifest.Revision < lastRevision)
        {
            return new CatalogVerifyResult
            {
                IsValid = false,
                IsRollback = true,
                Revision = manifest.Revision,
                Reason = $"Rejected catalog rollback: revision {manifest.Revision} is older than verified revision {lastRevision}."
            };
        }

        if (manifest.Revision > lastRevision)
        {
            SaveLastVerifiedRevision(manifest.Revision);
        }

        return new CatalogVerifyResult
        {
            IsValid = true,
            Revision = manifest.Revision
        };
    }

    public static string BuildSearchIndexCanonicalPayload(long revision, string publishedAt, string indexSha256)
        => $"search-index|{revision}|{publishedAt}|{indexSha256}";

    public CatalogVerifyResult VerifySearchIndex(byte[] indexGzBytes, string signatureManifestJson)
    {
        if (indexGzBytes == null || indexGzBytes.Length == 0)
            return new CatalogVerifyResult { IsValid = false, Reason = "Empty search index." };
        if (string.IsNullOrWhiteSpace(signatureManifestJson))
            return new CatalogVerifyResult { IsValid = false, Reason = "Missing search index signature manifest." };

        CatalogSignatureManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<CatalogSignatureManifest>(
                signatureManifestJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return new CatalogVerifyResult { IsValid = false, Reason = "Malformed search index signature JSON." };
        }

        if (manifest == null || manifest.Revision <= 0 || string.IsNullOrWhiteSpace(manifest.Signature))
            return new CatalogVerifyResult { IsValid = false, Reason = "Incomplete search index signature manifest." };

        var actualHash = Convert.ToHexString(SHA256.HashData(indexGzBytes)).ToLowerInvariant();
        if (!string.Equals(actualHash, manifest.AppsSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new CatalogVerifyResult
            {
                IsValid = false,
                Revision = manifest.Revision,
                Reason = "Search index hash does not match signed manifest."
            };
        }

        var canonical = BuildSearchIndexCanonicalPayload(manifest.Revision, manifest.PublishedAt, actualHash);
        if (!VerifyDetachedSignature(Encoding.UTF8.GetBytes(canonical), manifest.Signature))
        {
            return new CatalogVerifyResult
            {
                IsValid = false,
                Revision = manifest.Revision,
                Reason = "ECDSA search index signature verification failed."
            };
        }

        var revPath = PathSecurity.ResolveConfinedPath(_cacheDir, "verified_search_index_revision.txt");
        long lastRevision = 0;
        try
        {
            if (File.Exists(revPath) && long.TryParse(File.ReadAllText(revPath).Trim(), out var parsed) && parsed >= 0)
                lastRevision = parsed;
        }
        catch { }

        if (manifest.Revision < lastRevision)
        {
            return new CatalogVerifyResult
            {
                IsValid = false,
                IsRollback = true,
                Revision = manifest.Revision,
                Reason = $"Rejected search index rollback: revision {manifest.Revision} is older than verified revision {lastRevision}."
            };
        }

        if (manifest.Revision > lastRevision)
        {
            try
            {
                Directory.CreateDirectory(_cacheDir);
                BackgroundTaskService.AtomicWriteText(revPath, manifest.Revision.ToString());
            }
            catch { }
        }

        return new CatalogVerifyResult
        {
            IsValid = true,
            Revision = manifest.Revision
        };
    }

    public bool VerifyDetachedSignature(byte[] data, string base64Signature)
    {
        if (data == null || data.Length == 0 || string.IsNullOrWhiteSpace(base64Signature))
            return false;

        try
        {
            var sigBytes = Convert.FromBase64String(base64Signature.Trim());
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(_publicKeyPem);
            return ecdsa.VerifyData(data, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }
}
