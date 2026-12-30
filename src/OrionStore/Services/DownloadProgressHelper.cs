using System.Text.RegularExpressions;

namespace OrionStore.Services;

public static partial class DownloadProgressHelper
{
    [GeneratedRegex(@"(https?://[^\s?]+)\?[^\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex QueryStringRegex();

    public static (double SmoothedBps, string FormattedText) ComputeSmoothedSpeedAndEta(
        double previousBps,
        long deltaBytes,
        double elapsedSeconds,
        long bytesDownloaded,
        long? totalBytes)
    {
        if (elapsedSeconds <= 0 || deltaBytes < 0)
            return (previousBps, string.Empty);

        var instantBps = deltaBytes / elapsedSeconds;
        var smoothed = previousBps <= 0 ? instantBps : (0.25 * instantBps) + (0.75 * previousBps);

        var speedStr = smoothed >= 1024 * 1024
            ? $"{smoothed / (1024 * 1024):F1} MB/s"
            : $"{smoothed / 1024:F0} KB/s";

        if (totalBytes is > 0 && smoothed > 1 && bytesDownloaded < totalBytes.Value)
        {
            var remainingSec = (totalBytes.Value - bytesDownloaded) / smoothed;
            var etaStr = remainingSec >= 60
                ? $"{(int)(remainingSec / 60)}m {(int)(remainingSec % 60)}s left"
                : $"{Math.Max(1, (int)remainingSec)}s left";
            return (smoothed, $"{speedStr} · {etaStr}");
        }

        return (smoothed, speedStr);
    }

    public static string StripQueryString(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        return QueryStringRegex().Replace(input, "$1");
    }
}
