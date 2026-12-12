namespace OrionStore.Models;

public sealed class AppVariant
{
    public string Arch { get; init; } = "x64";
    public string Url { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public long? SizeBytes { get; init; }
    public PackageType PackageType { get; init; } = PackageType.Unknown;
    public string? Sha256 { get; init; }
}

public sealed class VersionOption
{
    public UpdateStream Stream { get; init; } = UpdateStream.Stable;
    public string Version { get; init; } = string.Empty;
    public DateTimeOffset? ReleaseDate { get; init; }
    public string? ReleaseNotes { get; init; }
    public List<AppVariant> Variants { get; init; } = [];
}

public sealed class AppItem
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string IconUrl { get; init; } = string.Empty;
    public string Version { get; init; } = "Latest";
    public string LatestVersion { get; init; } = "Latest";
    public string DownloadUrl { get; init; } = "#";
    public string? RepoUrl { get; init; }
    public string? GitHubRepo { get; init; }
    public string? GitLabRepo { get; init; }
    public string? GitLabDomain { get; init; }
    public string? CodebergRepo { get; init; }
    public string? ReleaseKeyword { get; init; }
    public string? PackageName { get; init; }
    public string Category { get; init; } = "Utility";
    public List<string> Tags { get; init; } = [];
    public PlatformType Platform { get; init; } = PlatformType.Unknown;
    public string Size { get; init; } = string.Empty;
    public string Author { get; init; } = "Unknown";
    public List<string> Screenshots { get; init; } = [];
    public string? OfficialSite { get; init; }
    public List<AppVariant> Variants { get; init; } = [];
    public List<VersionOption> AvailableVersions { get; init; } = [];

    public SourceProvider SourceProvider =>
        !string.IsNullOrWhiteSpace(GitHubRepo) || (RepoUrl?.Contains("github.com", StringComparison.OrdinalIgnoreCase) ?? false)
            ? SourceProvider.GitHub
            : !string.IsNullOrWhiteSpace(GitLabRepo) || (RepoUrl?.Contains("gitlab", StringComparison.OrdinalIgnoreCase) ?? false)
                ? SourceProvider.GitLab
                : !string.IsNullOrWhiteSpace(CodebergRepo) || (RepoUrl?.Contains("codeberg.org", StringComparison.OrdinalIgnoreCase) ?? false)
                    ? SourceProvider.Codeberg
                    : !string.IsNullOrWhiteSpace(DownloadUrl) && DownloadUrl != "#"
                        ? SourceProvider.Direct
                        : SourceProvider.Unknown;

    public bool IsPcApp => Platform == PlatformType.PC;
}
