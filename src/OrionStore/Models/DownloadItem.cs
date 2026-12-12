using CommunityToolkit.Mvvm.ComponentModel;

namespace OrionStore.Models;

public enum DownloadStatus
{
    Queued,
    Downloading,
    Paused,
    Verifying,
    Installing,
    Completed,
    Failed,
    Cancelled
}

public sealed partial class DownloadItem : ObservableObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string AppId { get; init; } = string.Empty;
    public string AppName { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string LocalFilePath { get; set; } = string.Empty;
    public PackageType PackageType { get; init; } = PackageType.Unknown;
    public string? ExpectedSha256 { get; init; }

    [ObservableProperty] private DownloadStatus _status = DownloadStatus.Queued;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private long _bytesDownloaded;
    [ObservableProperty] private long? _totalBytes;
    [ObservableProperty] private string _statusDetail = "Queued";
    [ObservableProperty] private string? _errorMessage;
}

public sealed partial class InstalledAppInfo : ObservableObject
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string DisplayVersion { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty; // Registry, MSIX, Portable
    public string? UninstallCommand { get; init; }
    public string? InstallLocation { get; init; }
    public string? PackageFullName { get; init; }

    [ObservableProperty] private bool? _isSelected = false;
}

public sealed class UpdateItem
{
    public required AppItem CatalogApp { get; init; }
    public required InstalledAppInfo InstalledApp { get; init; }
    public string AvailableVersion { get; init; } = string.Empty;
}
