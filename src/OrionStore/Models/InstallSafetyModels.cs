namespace OrionStore.Models;

public enum SignatureStatus
{
    SignedValid,
    SignedWithProblem,
    Unsigned,
    CouldNotVerify
}

public sealed class SignatureInfo
{
    public SignatureStatus Status { get; init; } = SignatureStatus.Unsigned;
    public string StatusLabel { get; init; } = "Unsigned";
    public string? Publisher { get; init; }
    public string? Issuer { get; init; }
    public string? Thumbprint { get; init; }
    public DateTimeOffset? ValidFrom { get; init; }
    public DateTimeOffset? ValidTo { get; init; }
    public string? ProblemDetail { get; init; }
    public bool SignerChangedFromPrevious { get; init; }
    public string? PreviousPublisher { get; init; }
}

public enum VirusTotalStatus
{
    Available,
    NotScanned,
    NoApiKey,
    RateLimited,
    OfflineOrError
}

public sealed class VirusTotalReport
{
    public VirusTotalStatus Status { get; init; }
    public string Sha256 { get; init; } = string.Empty;
    public int MaliciousCount { get; init; }
    public int SuspiciousCount { get; init; }
    public int HarmlessCount { get; init; }
    public int UndetectedCount { get; init; }
    public int TotalEngines => MaliciousCount + SuspiciousCount + HarmlessCount + UndetectedCount;
    public string ReportUrl => $"https://www.virustotal.com/gui/file/{Sha256}";
    public string Summary { get; init; } = string.Empty;
    public bool FromCache { get; init; }
    public DateTimeOffset CachedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class InstallSafetyReport
{
    public string FileName { get; init; } = string.Empty;
    public long FileSizeBytes { get; init; }
    public string Sha256 { get; init; } = string.Empty;
    public SignatureInfo Signature { get; init; } = new();
    public VirusTotalReport? VirusTotal { get; init; }
}
