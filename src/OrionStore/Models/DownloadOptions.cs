namespace OrionStore.Models;

public sealed class DownloadOptions
{
    public int MaxParts { get; set; } = 4;
    public int SpeedLimitKBps { get; set; } = 0; // 0 = unlimited
    public bool UseDnsOverHttps { get; set; } = false;
}

public sealed class DownloadPartState
{
    public int Index { get; init; }
    public long Start { get; init; }
    public long End { get; init; }
    public long Downloaded { get; set; }
    public bool Completed { get; set; }
}

public sealed class DownloadResumeMetadata
{
    public string Url { get; init; } = string.Empty;
    public long TotalBytes { get; init; }
    public string? ETag { get; init; }
    public string? LastModified { get; init; }
    public List<DownloadPartState> Parts { get; init; } = [];
}

public sealed class ConnectionTestResult
{
    public bool Success { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string Details { get; init; } = string.Empty;
}
