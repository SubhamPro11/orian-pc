using CommunityToolkit.Mvvm.ComponentModel;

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
    public long? ReleaseId { get; init; }
    public string Version { get; init; } = string.Empty;
    public DateTimeOffset? ReleaseDate { get; init; }
    public string? ReleaseNotes { get; init; }
    public List<AppVariant> Variants { get; init; } = [];
}

public sealed class AppItem : ObservableObject
{
    private string _version = "Latest";
    private string _latestVersion = "Latest";
    private string _downloadUrl = "#";
    private string _size = string.Empty;

    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string IconUrl { get; init; } = string.Empty;
    public string Version { get => _version; set => SetProperty(ref _version, value); }
    public string LatestVersion { get => _latestVersion; set => SetProperty(ref _latestVersion, value); }
    public string DownloadUrl { get => _downloadUrl; set => SetProperty(ref _downloadUrl, value); }
    public string? RepoUrl { get; init; }
    public string? GitHubRepo { get; init; }
    public string? GitLabRepo { get; init; }
    public string? GitLabDomain { get; init; }
    public string? CodebergRepo { get; init; }
    public string? ReleaseKeyword { get; init; }
    public string? PackageName { get; init; }
    public string? WinGetId { get; init; }
    public string? WinGetIconUrl { get; set; }
    public bool Hidden { get; init; }
    public string Category { get; init; } = "Utility";
    public string License { get; init; } = string.Empty;
    public List<string> Tags { get; init; } = [];
    public PlatformType Platform { get; init; } = PlatformType.Unknown;
    public string Size { get => _size; set => SetProperty(ref _size, value); }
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
                    : !string.IsNullOrWhiteSpace(WinGetId) && (string.IsNullOrWhiteSpace(DownloadUrl) || DownloadUrl == "#")
                        ? SourceProvider.WinGet
                        : !string.IsNullOrWhiteSpace(DownloadUrl) && DownloadUrl != "#"
                            ? SourceProvider.Direct
                            : SourceProvider.Unknown;

    public bool IsPcApp => Platform == PlatformType.PC;

    public string? GitHubOwner
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(GitHubRepo))
            {
                var parts = GitHubRepo.Trim().Trim('/').Split('/');
                if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]))
                    return parts[0];
            }

            if (!string.IsNullOrWhiteSpace(RepoUrl) &&
                Uri.TryCreate(RepoUrl, UriKind.Absolute, out var uri) &&
                uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            {
                var segs = uri.AbsolutePath.Trim('/').Split('/');
                if (segs.Length >= 1 && !string.IsNullOrWhiteSpace(segs[0]))
                    return segs[0];
            }

            return null;
        }
    }
}
