using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace OrionStore.Models;

public sealed partial class OrbitSource : ObservableObject
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string NormalizedUrl { get; set; } = string.Empty;
    public SourceProvider Provider { get; init; } = SourceProvider.Unknown;
    public string RepoPath { get; set; } = string.Empty;

    [ObservableProperty] private bool _includePreReleases;
    [ObservableProperty] private string _fileNameFilter = string.Empty;
    [ObservableProperty] private int _checkIntervalHours = 12;
    [ObservableProperty] private string? _preferredAssetFileName;
    [ObservableProperty] private string? _preferredAssetPattern;
    [ObservableProperty] private string _selectedRuleReason = "Not checked yet";
    [ObservableProperty] private string? _installedVersion;
    [ObservableProperty] private long? _installedReleaseId;
    [ObservableProperty] private DateTimeOffset? _installedPublishedAt;
    [ObservableProperty] private string? _latestVersion;
    [ObservableProperty] private long? _latestReleaseId;
    [ObservableProperty] private DateTimeOffset? _latestPublishedAt;
    [ObservableProperty] private DateTimeOffset? _lastCheckedUtc;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private string _selectedDownloadUrl = "#";
    [ObservableProperty] private string? _pendingRenameUrl;

    [JsonIgnore]
    public List<AppVariant> AvailableVariants { get; set; } = [];

    [JsonIgnore]
    public AppVariant? SelectedVariant { get; set; }

    [JsonIgnore]
    public string ProviderLabel => Provider.ToString();

    [JsonIgnore]
    public string DisplayInstalledVersion => string.IsNullOrWhiteSpace(InstalledVersion) ? "unknown" : InstalledVersion!;

    [JsonIgnore]
    public string ChecksumLabel => !string.IsNullOrWhiteSpace(SelectedVariant?.Sha256)
        ? $"SHA-256: {SelectedVariant.Sha256}"
        : "No checksum published";

    [JsonIgnore]
    public bool HasPendingRename => !string.IsNullOrWhiteSpace(PendingRenameUrl);

    public AppItem ToAppItem()
    {
        return new AppItem
        {
            Id = Id,
            Name = Name,
            Description = $"Followed via Orbit ({NormalizedUrl})",
            Platform = PlatformType.PC,
            RepoUrl = NormalizedUrl,
            GitHubRepo = Provider == SourceProvider.GitHub ? RepoPath : null,
            GitLabRepo = Provider == SourceProvider.GitLab ? RepoPath : null,
            CodebergRepo = Provider == SourceProvider.Codeberg ? RepoPath : null,
            ReleaseKeyword = string.IsNullOrWhiteSpace(FileNameFilter) ? null : FileNameFilter.Trim(),
            Version = string.IsNullOrWhiteSpace(LatestVersion) ? "Latest" : LatestVersion,
            LatestVersion = string.IsNullOrWhiteSpace(LatestVersion) ? "Latest" : LatestVersion,
            DownloadUrl = SelectedVariant?.Url ?? SelectedDownloadUrl,
            Variants = AvailableVariants.ToList(),
            Category = "Orbit",
            Tags = ["Orbit"]
        };
    }
}
