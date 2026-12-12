using System.Text.RegularExpressions;
using OrionStore.Models;

namespace OrionStore.Services;

public static class WinGetHelpers
{
    private const int ErrorSuccessRebootRequired = 3010;
    private const int WingetRebootRequired = unchecked((int)0x8A150108);

    public static List<AppItem> MergeCatalogAndWinGet(
        IReadOnlyList<AppItem> catalogApps,
        IReadOnlyList<WinGetPackageInfo> wingetPackages)
    {
        var merged = new List<AppItem>(catalogApps);
        var byWingetId = new Dictionary<string, AppItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var app in catalogApps)
        {
            if (!string.IsNullOrWhiteSpace(app.WinGetId))
            {
                byWingetId.TryAdd(app.WinGetId.Trim(), app);
            }
        }

        foreach (var pkg in wingetPackages)
        {
            if (string.IsNullOrWhiteSpace(pkg.Id)) continue;

            // Deduplicate ONLY on confirmed package ID, never on display name alone
            if (byWingetId.TryGetValue(pkg.Id.Trim(), out var existing))
            {
                if (string.IsNullOrWhiteSpace(existing.WinGetIconUrl) && !string.IsNullOrWhiteSpace(pkg.IconUrl))
                {
                    existing.WinGetIconUrl = pkg.IconUrl;
                }
                continue;
            }

            var item = new AppItem
            {
                Id = $"winget:{pkg.Id}",
                Name = string.IsNullOrWhiteSpace(pkg.Name) ? pkg.Id : pkg.Name,
                Description = string.IsNullOrWhiteSpace(pkg.License)
                    ? $"WinGet package {pkg.Id}"
                    : $"WinGet package {pkg.Id} · License: {pkg.License}",
                Author = string.IsNullOrWhiteSpace(pkg.Publisher) ? "WinGet" : pkg.Publisher,
                Version = string.IsNullOrWhiteSpace(pkg.Version) ? "Latest" : pkg.Version,
                LatestVersion = string.IsNullOrWhiteSpace(pkg.Version) ? "Latest" : pkg.Version,
                Platform = PlatformType.PC,
                Category = "WinGet",
                WinGetId = pkg.Id,
                WinGetIconUrl = pkg.IconUrl,
                OfficialSite = pkg.LicenseUrl,
                Size = "WinGet"
            };

            merged.Add(item);
            byWingetId.TryAdd(pkg.Id.Trim(), item);
        }

        return merged;
    }

    public static bool IsWingetVersionSupported(string? rawVersion, out Version? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(rawVersion)) return false;

        var m = Regex.Match(rawVersion.Trim(), @"v?(\d+\.\d+(?:\.\d+)?)");
        if (!m.Success || !Version.TryParse(m.Groups[1].Value, out parsed))
            return false;

        return parsed >= new Version(1, 4);
    }

    public static WinGetOperationResult MapCliExitCode(int exitCode, string? stderr, bool usedCliFallback, string? fallbackReason)
    {
        if (exitCode == 0)
        {
            return new WinGetOperationResult
            {
                Success = true,
                ExitCode = 0,
                UsedCliFallback = usedCliFallback,
                FallbackReason = fallbackReason
            };
        }

        if (exitCode == ErrorSuccessRebootRequired || exitCode == WingetRebootRequired)
        {
            return new WinGetOperationResult
            {
                Success = true,
                RebootRequired = true,
                ExitCode = exitCode,
                UsedCliFallback = usedCliFallback,
                FallbackReason = fallbackReason
            };
        }

        var detail = string.IsNullOrWhiteSpace(stderr)
            ? $"Installer exited with code {exitCode} (0x{exitCode:X8})."
            : stderr.Trim();

        return new WinGetOperationResult
        {
            Success = false,
            ExitCode = exitCode,
            ErrorMessage = detail,
            UsedCliFallback = usedCliFallback,
            FallbackReason = fallbackReason
        };
    }

    public static List<WinGetPackageInfo> ParseCliTable(string stdout, bool isUpgradeTable = false)
    {
        var results = new List<WinGetPackageInfo>();
        if (string.IsNullOrWhiteSpace(stdout)) return results;

        var lines = stdout.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        var sepIndex = Array.FindIndex(lines, l => l.TrimStart().StartsWith("---", StringComparison.Ordinal));
        if (sepIndex <= 0) return results;

        var header = lines[sepIndex - 1];
        var idIdx = header.IndexOf("Id", StringComparison.OrdinalIgnoreCase);
        var verIdx = header.IndexOf("Version", StringComparison.OrdinalIgnoreCase);
        if (idIdx <= 0 || verIdx <= idIdx) return results;

        var availIdx = isUpgradeTable ? header.IndexOf("Available", StringComparison.OrdinalIgnoreCase) : -1;
        var srcIdx = header.IndexOf("Source", StringComparison.OrdinalIgnoreCase);

        for (int i = sepIndex + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length <= verIdx || line.StartsWith("---", StringComparison.Ordinal)) continue;
            if (line.Contains("upgrades available", StringComparison.OrdinalIgnoreCase)) continue;

            var name = SafeSlice(line, 0, idIdx).Trim();
            var id = SafeSlice(line, idIdx, verIdx - idIdx).Trim();
            if (string.IsNullOrWhiteSpace(id) || id.Contains(' ')) continue;

            var verEnd = availIdx > verIdx ? availIdx : (srcIdx > verIdx ? srcIdx : line.Length);
            var version = SafeSlice(line, verIdx, verEnd - verIdx).Trim();

            string? available = null;
            if (availIdx > verIdx)
            {
                var availEnd = srcIdx > availIdx ? srcIdx : line.Length;
                available = SafeSlice(line, availIdx, availEnd - availIdx).Trim();
            }

            results.Add(new WinGetPackageInfo
            {
                Id = id,
                Name = string.IsNullOrWhiteSpace(name) ? id : name,
                Version = available ?? version,
                InstalledVersion = isUpgradeTable ? version : null,
                AvailableVersion = available
            });
        }

        return results;
    }

    public static List<WinGetAgreement> ParseCliShowAgreements(string stdout)
    {
        var agreements = new List<WinGetAgreement>();
        if (string.IsNullOrWhiteSpace(stdout)) return agreements;

        foreach (var raw in stdout.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("License:", StringComparison.OrdinalIgnoreCase))
                agreements.Add(new WinGetAgreement("License", line["License:".Length..].Trim()));
            else if (line.StartsWith("License Url:", StringComparison.OrdinalIgnoreCase))
                agreements.Add(new WinGetAgreement("License URL", line["License Url:".Length..].Trim(), line["License Url:".Length..].Trim()));
            else if (line.StartsWith("Release Notes Url:", StringComparison.OrdinalIgnoreCase))
                agreements.Add(new WinGetAgreement("Release Notes", line["Release Notes Url:".Length..].Trim(), line["Release Notes Url:".Length..].Trim()));
        }

        return agreements;
    }

    private static string SafeSlice(string s, int start, int length)
    {
        if (start >= s.Length || length <= 0) return string.Empty;
        return s.Substring(start, Math.Min(length, s.Length - start));
    }
}
