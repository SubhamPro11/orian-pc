namespace OrionStore.Models;

public sealed class IgnoredUpdateEntry
{
    public string AppId { get; init; } = string.Empty;
    public string AppName { get; init; } = string.Empty;
    public string IgnoredVersion { get; init; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class BackgroundUpdateSettings
{
    public bool Enabled { get; set; }
    public int IntervalHours { get; set; } = 12; // 6, 12, or 24
    public bool QuietHoursEnabled { get; set; }
    public int QuietStartHour { get; set; } = 22; // 22:00
    public int QuietEndHour { get; set; } = 7;    // 07:00
    public DateTimeOffset? LastCheckedUtc { get; set; }
    public string? LastError { get; set; }
}

public sealed class BackgroundCheckResult
{
    public bool Checked { get; init; }
    public string? SkippedReason { get; init; }
    public int UpdatesFound { get; init; }
    public bool Notified { get; init; }
}
