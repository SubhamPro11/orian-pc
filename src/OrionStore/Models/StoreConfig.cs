namespace OrionStore.Models;

public sealed class StoreNotice
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public bool Show { get; init; }
}

public sealed class StoreConfig
{
    public string AppsJsonUrl { get; init; } = string.Empty;
    public string? MirrorJsonUrl { get; init; }
    public bool MaintenanceMode { get; init; }
    public string? MaintenanceMessage { get; init; }
    public string? Announcement { get; init; }
    public StoreNotice? Notice { get; init; }
    public string? MinStoreVersion { get; init; }
    public string? LatestStoreVersion { get; init; }
    public string? StoreDownloadUrl { get; init; }
    public string? SupportEmail { get; init; }
}

public sealed class RateLimitInfo
{
    public int Limit { get; init; }
    public int Remaining { get; init; }
    public DateTimeOffset? ResetUtc { get; init; }
    public bool IsLimited => Limit > 0 && Remaining <= 0;
}

public sealed class CatalogLoadResult
{
    public List<AppItem> Apps { get; init; } = [];
    public StoreConfig? Config { get; init; }
    public HashSet<string> HiddenIds { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsFromCache { get; init; }
    public string SourceName { get; init; } = string.Empty;
    public DateTimeOffset? UpdatedAtUtc { get; init; }
    public string? ErrorMessage { get; init; }
}
