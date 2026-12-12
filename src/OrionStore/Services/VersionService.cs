using System.Text.RegularExpressions;
using OrionStore.Models;

namespace OrionStore.Services;

public static partial class VersionService
{
    [GeneratedRegex(@"v?(\d+(?:\.\d+)+(?:-(?:alpha|beta|rc|nightly|dev|pre)[0-9A-Za-z.-]*)?)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionExtractRegex();

    public static string ExtractVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var match = VersionExtractRegex().Match(raw);
        return match.Success ? match.Groups[1].Value : raw.Trim().TrimStart('v', 'V');
    }

    public static UpdateStream DetectStream(string? fileName, string? tagName, bool isPrerelease)
    {
        var combined = $"{fileName} {tagName}".ToLowerInvariant();
        if (combined.Contains("nightly") || combined.Contains("canary") || combined.Contains("dev"))
            return UpdateStream.Nightly;
        if (combined.Contains("alpha"))
            return UpdateStream.Alpha;
        if (isPrerelease || combined.Contains("beta") || combined.Contains("rc"))
            return UpdateStream.Beta;
        return UpdateStream.Stable;
    }

    /// <summary>
    /// Compares two version strings. Returns &gt; 0 if left &gt; right, &lt; 0 if left &lt; right, 0 if equal.
    /// </summary>
    public static int Compare(string? left, string? right)
    {
        var lClean = ExtractVersion(left);
        var rClean = ExtractVersion(right);
        if (string.Equals(lClean, rClean, StringComparison.OrdinalIgnoreCase)) return 0;

        var (lCore, lPre) = SplitPrerelease(lClean);
        var (rCore, rPre) = SplitPrerelease(rClean);

        var lParts = ParseNumericParts(lCore);
        var rParts = ParseNumericParts(rCore);
        var maxLen = Math.Max(lParts.Length, rParts.Length);

        for (int i = 0; i < maxLen; i++)
        {
            var lp = i < lParts.Length ? lParts[i] : 0;
            var rp = i < rParts.Length ? rParts[i] : 0;
            if (lp != rp) return lp.CompareTo(rp);
        }

        // Stable release (no prerelease tag) > prerelease
        if (string.IsNullOrEmpty(lPre) && !string.IsNullOrEmpty(rPre)) return 1;
        if (!string.IsNullOrEmpty(lPre) && string.IsNullOrEmpty(rPre)) return -1;
        return string.Compare(lPre, rPre, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNewer(string? candidateVersion, string? installedVersion) =>
        Compare(candidateVersion, installedVersion) > 0;

    private static (string Core, string Prerelease) SplitPrerelease(string version)
    {
        var plusIdx = version.IndexOf('+');
        if (plusIdx >= 0) version = version[..plusIdx];

        var dashIdx = version.IndexOf('-');
        if (dashIdx < 0) return (version, string.Empty);
        return (version[..dashIdx], version[(dashIdx + 1)..]);
    }

    private static int[] ParseNumericParts(string core)
    {
        if (string.IsNullOrWhiteSpace(core)) return [];
        var segments = core.Split('.');
        var nums = new int[segments.Length];
        for (int i = 0; i < segments.Length; i++)
        {
            nums[i] = int.TryParse(segments[i], out var val) ? val : 0;
        }
        return nums;
    }
}
