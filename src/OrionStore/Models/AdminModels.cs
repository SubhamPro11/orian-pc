namespace OrionStore.Models;

public sealed class CatalogSignatureManifest
{
    public long Revision { get; init; }
    public string PublishedAt { get; init; } = string.Empty;
    public string Algorithm { get; init; } = "ECDSA-P256-SHA256";
    public string AppsSha256 { get; init; } = string.Empty;
    public string ConfigSha256 { get; init; } = string.Empty;
    public string Signature { get; init; } = string.Empty;
}

public sealed class CatalogVerifyResult
{
    public bool IsValid { get; init; }
    public bool IsRollback { get; init; }
    public long Revision { get; init; }
    public string? Reason { get; init; }
}

public sealed class GitHubDeviceCodeResponse
{
    public string DeviceCode { get; init; } = string.Empty;
    public string UserCode { get; init; } = string.Empty;
    public string VerificationUri { get; init; } = "https://github.com/login/device";
    public int ExpiresIn { get; init; } = 900;
    public int Interval { get; init; } = 5;
}

public sealed class GitHubAuthState
{
    public bool IsSignedIn { get; init; }
    public string? Username { get; init; }
    public bool HasWriteAccess { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed class CatalogCommitInfo
{
    public string Sha { get; init; } = string.Empty;
    public string ShortSha => Sha.Length >= 7 ? Sha[..7] : Sha;
    public string Message { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public DateTimeOffset Date { get; init; }
}

public sealed class SelfUpdateInfo
{
    public bool Available { get; init; }
    public string Version { get; init; } = string.Empty;
    public string AssetName { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public string? ExpectedSha256 { get; init; }
    public bool IsChecksumVerified { get; init; }
    public string? ReleaseNotesUrl { get; init; }
    public string? ErrorMessage { get; init; }
}
