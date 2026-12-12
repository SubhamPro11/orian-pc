namespace OrionStore.Models;

public sealed record WinGetAgreement(string Label, string Text, string? Url = null);

public sealed class WinGetPackageInfo
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string? InstalledVersion { get; init; }
    public string? AvailableVersion { get; init; }
    public string? IconUrl { get; init; }
    public string? License { get; init; }
    public string? LicenseUrl { get; init; }
    public string SourceName { get; init; } = "winget";
    public List<WinGetAgreement> Agreements { get; init; } = [];
}

public sealed class WinGetAvailability
{
    public bool Available { get; init; }
    public bool UsingCom { get; init; }
    public bool IsMissingOrOutdated { get; init; }
    public string? DiagnosticMessage { get; init; }
}

public sealed class WinGetOperationResult
{
    public bool Success { get; init; }
    public bool RebootRequired { get; init; }
    public bool Cancelled { get; init; }
    public bool UsedCliFallback { get; init; }
    public string? FallbackReason { get; init; }
    public int ExitCode { get; init; }
    public string? ErrorMessage { get; init; }
}
