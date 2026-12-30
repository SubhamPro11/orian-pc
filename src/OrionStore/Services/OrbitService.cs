using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using OrionStore.Models;

namespace OrionStore.Services;

public interface IOrbitService
{
    IReadOnlyList<OrbitSource> GetSources();
    (bool Success, OrbitSource? Source, string? Error) AddOrUpdateSource(
        string rawUrl,
        string? customName = null,
        bool includePreReleases = false,
        string? fileNameFilter = null,
        int checkIntervalHours = 12);
    bool RemoveSource(string id);
    void SavePreferredAsset(string id, string fileName);
    void MarkInstalledVersion(string id, string version, long? releaseId = null, DateTimeOffset? publishedAt = null);
    bool ConfirmRename(string id);
    Task<OrbitSource?> CheckSourceAsync(string id, CancellationToken ct = default);
    string ExportJson();
    (int ImportedCount, int SkippedCount) ImportJson(string json);
}

public sealed partial class OrbitService : IOrbitService
{
    public const int MaxImportEntries = 100;
    public const int MaxImportBytes = 512 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private readonly IReleaseService _releaseService;
    private readonly ILogService? _log;
    private readonly string _storePath;
    private readonly List<OrbitSource> _sources = [];
    private readonly Lock _lock = new();

    [GeneratedRegex(@"v?\d+\.\d+(?:\.\d+)*(?:-[A-Za-z0-9.]+)?", RegexOptions.IgnoreCase)]
    private static partial Regex VersionTokenRegex();

    public OrbitService(
        IReleaseService releaseService,
        string? storePath = null,
        ILogService? log = null)
    {
        _releaseService = releaseService;
        _log = log;
        _storePath = storePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "orbit_sources.json");
        Load();
    }

    public IReadOnlyList<OrbitSource> GetSources()
    {
        lock (_lock)
        {
            return _sources.ToList();
        }
    }

    public static bool TryNormalizeRepoUrl(
        string? rawUrl,
        out SourceProvider provider,
        out string repoPath,
        out string normalizedUrl,
        out string? error)
    {
        provider = SourceProvider.Unknown;
        repoPath = string.Empty;
        normalizedUrl = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "Enter a repository URL.";
            return false;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            error = "Repository URL must use https://.";
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host is "github.com" or "www.github.com")
            provider = SourceProvider.GitHub;
        else if (host is "gitlab.com" or "www.gitlab.com")
            provider = SourceProvider.GitLab;
        else if (host is "codeberg.org" or "www.codeberg.org")
            provider = SourceProvider.Codeberg;
        else
        {
            error = "Supported hosts are github.com, gitlab.com, and codeberg.org.";
            return false;
        }

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        if (segments.Any(s => s is "." or ".."))
        {
            error = "Invalid repository path.";
            return false;
        }

        if (segments.Count < 2)
        {
            error = "URL must include owner and repository name (e.g. https://github.com/owner/repo).";
            return false;
        }

        if (provider == SourceProvider.GitLab)
        {
            var dashIdx = segments.IndexOf("-");
            if (dashIdx >= 2)
            {
                segments = segments.Take(dashIdx).ToList();
            }
            else
            {
                // Also handle /releases/tag/... or /tree/... without /-/
                for (int i = 2; i < segments.Count; i++)
                {
                    if (segments[i] is "releases" or "tree" or "blob" or "tags" or "issues")
                    {
                        segments = segments.Take(i).ToList();
                        break;
                    }
                }
            }
        }
        else
        {
            segments = segments.Take(2).ToList();
        }

        var last = segments[^1];
        if (last.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            segments[^1] = last[..^4];

        if (string.IsNullOrWhiteSpace(segments[0]) || string.IsNullOrWhiteSpace(segments[^1]))
        {
            error = "URL must include owner and repository name.";
            return false;
        }

        repoPath = string.Join('/', segments);
        var canonicalHost = provider switch
        {
            SourceProvider.GitHub => "github.com",
            SourceProvider.GitLab => "gitlab.com",
            SourceProvider.Codeberg => "codeberg.org",
            _ => host
        };
        normalizedUrl = $"https://{canonicalHost}/{repoPath}";
        return true;
    }

    public static string NormalizeAssetPattern(string fileName, string? version = null)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return string.Empty;
        var result = fileName.Trim();

        if (!string.IsNullOrWhiteSpace(version))
        {
            var v = version.Trim().TrimStart('v', 'V');
            if (!string.IsNullOrEmpty(v))
            {
                result = result.Replace("v" + v, "{ver}", StringComparison.OrdinalIgnoreCase);
                result = result.Replace(v, "{ver}", StringComparison.OrdinalIgnoreCase);
            }
        }

        result = VersionTokenRegex().Replace(result, "{ver}");
        return result;
    }

    public static bool MatchesFileNameFilter(string fileName, string? fileNameFilter)
    {
        if (string.IsNullOrWhiteSpace(fileNameFilter)) return true;
        var filter = fileNameFilter.Trim();

        string? pattern = null;
        if (filter.Length > 2 && filter.StartsWith('/') && filter.EndsWith('/'))
            pattern = filter[1..^1];
        else if (filter.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            pattern = filter[6..];

        if (pattern != null)
        {
            try
            {
                return Regex.IsMatch(fileName, pattern, RegexOptions.IgnoreCase, RegexTimeout);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        return fileName.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    public static AppItem? FindCatalogDuplicate(IReadOnlyList<AppItem> catalogApps, SourceProvider provider, string repoPath)
    {
        foreach (var app in catalogApps)
        {
            if (app.SourceProvider != provider) continue;
            var candidateUrl = app.RepoUrl;
            if (string.IsNullOrWhiteSpace(candidateUrl))
            {
                candidateUrl = provider switch
                {
                    SourceProvider.GitHub when !string.IsNullOrWhiteSpace(app.GitHubRepo) => $"https://github.com/{app.GitHubRepo}",
                    SourceProvider.GitLab when !string.IsNullOrWhiteSpace(app.GitLabRepo) => $"https://gitlab.com/{app.GitLabRepo}",
                    SourceProvider.Codeberg when !string.IsNullOrWhiteSpace(app.CodebergRepo) => $"https://codeberg.org/{app.CodebergRepo}",
                    _ => null
                };
            }
            if (TryNormalizeRepoUrl(candidateUrl, out var p, out var rp, out _, out _) &&
                p == provider &&
                rp.Equals(repoPath, StringComparison.OrdinalIgnoreCase))
            {
                return app;
            }
        }
        return null;
    }

    public static bool IsOrbitUpdateAvailable(OrbitSource src)
    {
        // Unknown installed version must never produce a false update.
        if (string.IsNullOrWhiteSpace(src.InstalledVersion) ||
            src.InstalledVersion.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(src.LatestVersion))
        {
            return false;
        }

        var installedHasDigits = src.InstalledVersion.Any(char.IsDigit);
        var latestHasDigits = src.LatestVersion.Any(char.IsDigit);
        if (installedHasDigits && latestHasDigits)
        {
            return VersionService.IsNewer(src.LatestVersion, src.InstalledVersion);
        }

        // Fallback for non-semver tags (e.g., "rolling", "nightly")
        if (src.LatestReleaseId > 0 && src.InstalledReleaseId > 0)
            return src.LatestReleaseId > src.InstalledReleaseId;

        if (src.LatestPublishedAt.HasValue && src.InstalledPublishedAt.HasValue)
            return src.LatestPublishedAt.Value > src.InstalledPublishedAt.Value;

        return false;
    }

    public static string GetCurrentMachineArch()
    {
        return RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "ARM64",
            Architecture.X86 => "x86",
            _ => "x64"
        };
    }

    public static (AppVariant? Selected, string RuleReason) SelectBestWindowsAsset(
        IReadOnlyList<AppVariant> variants,
        string machineArch,
        string? fileNameFilter = null,
        string? preferredPattern = null,
        string? preferredFileName = null,
        string? releaseVersion = null)
    {
        if (variants.Count == 0)
            return (null, "No release assets found.");

        if (!string.IsNullOrWhiteSpace(preferredPattern))
        {
            var matchedPattern = variants.FirstOrDefault(v =>
                NormalizeAssetPattern(v.FileName, releaseVersion).Equals(preferredPattern.Trim(), StringComparison.OrdinalIgnoreCase));
            if (matchedPattern != null)
            {
                return (matchedPattern, $"Remembered pattern '{preferredPattern}': {matchedPattern.FileName}");
            }
        }

        if (!string.IsNullOrWhiteSpace(preferredFileName))
        {
            var preferred = variants.FirstOrDefault(v =>
                v.FileName.Equals(preferredFileName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (preferred != null)
            {
                return (preferred, $"Remembered user choice: {preferred.FileName}");
            }
        }

        var windowsVariants = variants
            .Where(v => v.PackageType is PackageType.Msix or PackageType.Msi or PackageType.Exe or PackageType.Zip)
            .ToList();

        if (windowsVariants.Count == 0)
            return (null, "No Windows installer or ZIP assets (.msix, .msi, .exe, .zip) found.");

        if (!string.IsNullOrWhiteSpace(fileNameFilter))
        {
            var filtered = windowsVariants
                .Where(v => MatchesFileNameFilter(v.FileName, fileNameFilter))
                .ToList();
            if (filtered.Count == 0)
                return (null, $"No Windows assets matched filter '{fileNameFilter.Trim()}'.");
            windowsVariants = filtered;
        }

        int Score(AppVariant v)
        {
            int score = 0;
            if (v.Arch.Equals(machineArch, StringComparison.OrdinalIgnoreCase))
                score += 100;
            else if (machineArch.Equals("ARM64", StringComparison.OrdinalIgnoreCase) && v.Arch.Equals("x64", StringComparison.OrdinalIgnoreCase))
                score += 40;
            else if (v.Arch.Equals("x86", StringComparison.OrdinalIgnoreCase))
                score += 20;
            else
                score -= 100;

            score += v.PackageType switch
            {
                PackageType.Msix => 30,
                PackageType.Msi => 25,
                PackageType.Exe => 20,
                PackageType.Zip => 10,
                _ => 0
            };

            var lower = v.FileName.ToLowerInvariant();
            if (lower.Contains("setup") || lower.Contains("installer")) score += 5;
            if (lower.Contains("portable")) score += 2;
            return score;
        }

        var best = windowsVariants
            .OrderByDescending(Score)
            .ThenBy(v => v.FileName, StringComparer.OrdinalIgnoreCase)
            .First();

        var reason = $"Matched {best.Arch} {best.PackageType} for {machineArch} (rule: exact arch > x64 emulation > x86; MSIX > MSI > EXE > ZIP)";
        return (best, reason);
    }

    public (bool Success, OrbitSource? Source, string? Error) AddOrUpdateSource(
        string rawUrl,
        string? customName = null,
        bool includePreReleases = false,
        string? fileNameFilter = null,
        int checkIntervalHours = 12)
    {
        if (!TryNormalizeRepoUrl(rawUrl, out var provider, out var repoPath, out var normalizedUrl, out var error))
        {
            return (false, null, error);
        }

        var id = $"orbit:{provider.ToString().ToLowerInvariant()}:{repoPath.ToLowerInvariant()}";
        var defaultName = repoPath.Split('/').LastOrDefault() ?? repoPath;
        var name = string.IsNullOrWhiteSpace(customName) ? defaultName : customName.Trim();

        lock (_lock)
        {
            var existing = _sources.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (!string.IsNullOrWhiteSpace(customName)) existing.Name = name;
                existing.IncludePreReleases = includePreReleases;
                existing.FileNameFilter = fileNameFilter?.Trim() ?? string.Empty;
                existing.CheckIntervalHours = Math.Clamp(checkIntervalHours, 1, 168);
                Save();
                return (true, existing, null);
            }

            var source = new OrbitSource
            {
                Id = id,
                Name = name,
                NormalizedUrl = normalizedUrl,
                Provider = provider,
                RepoPath = repoPath,
                IncludePreReleases = includePreReleases,
                FileNameFilter = fileNameFilter?.Trim() ?? string.Empty,
                CheckIntervalHours = Math.Clamp(checkIntervalHours, 1, 168)
            };
            _sources.Add(source);
            Save();
            return (true, source, null);
        }
    }

    public bool RemoveSource(string id)
    {
        lock (_lock)
        {
            var removed = _sources.RemoveAll(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed) Save();
            return removed;
        }
    }

    public void SavePreferredAsset(string id, string fileName)
    {
        lock (_lock)
        {
            var src = _sources.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (src == null) return;
            var safeName = PathSecurity.SanitizeFileName(fileName);
            src.PreferredAssetFileName = safeName;
            src.PreferredAssetPattern = NormalizeAssetPattern(safeName, src.LatestVersion);
            var chosen = src.AvailableVariants.FirstOrDefault(v => v.FileName.Equals(safeName, StringComparison.OrdinalIgnoreCase));
            if (chosen != null)
            {
                src.SelectedVariant = chosen;
                src.SelectedDownloadUrl = chosen.Url;
                src.SelectedRuleReason = $"Remembered pattern '{src.PreferredAssetPattern}': {chosen.FileName}";
            }
            Save();
        }
    }

    public void MarkInstalledVersion(string id, string version, long? releaseId = null, DateTimeOffset? publishedAt = null)
    {
        lock (_lock)
        {
            var src = _sources.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (src == null) return;
            src.InstalledVersion = string.IsNullOrWhiteSpace(version) ? null : version.Trim();
            src.InstalledReleaseId = releaseId ?? src.LatestReleaseId;
            src.InstalledPublishedAt = publishedAt ?? src.LatestPublishedAt;
            Save();
        }
    }

    public bool ConfirmRename(string id)
    {
        lock (_lock)
        {
            var src = _sources.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (src == null || string.IsNullOrWhiteSpace(src.PendingRenameUrl)) return false;

            if (!TryNormalizeRepoUrl(src.PendingRenameUrl, out _, out var newRepoPath, out var newNormalizedUrl, out _))
                return false;

            src.NormalizedUrl = newNormalizedUrl;
            src.RepoPath = newRepoPath;
            src.PendingRenameUrl = null;
            src.StatusMessage = $"Updated repository URL to {newNormalizedUrl}.";
            Save();
            return true;
        }
    }

    public async Task<OrbitSource?> CheckSourceAsync(string id, CancellationToken ct = default)
    {
        OrbitSource? source;
        lock (_lock)
        {
            source = _sources.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        }
        if (source == null) return null;

        var res = await _releaseService.FetchReleasesAsync(source.ToAppItem(), ct);
        source.LastCheckedUtc = DateTimeOffset.UtcNow;

        if (!string.IsNullOrWhiteSpace(res.RedirectedRepoUrl) &&
            !res.RedirectedRepoUrl.Equals(source.NormalizedUrl, StringComparison.OrdinalIgnoreCase))
        {
            source.PendingRenameUrl = res.RedirectedRepoUrl;
            source.StatusMessage = $"Repository moved to {res.RedirectedRepoUrl}. Confirm to update the stored URL.";
            Save();
            return source;
        }

        if (res.IsRateLimited)
        {
            source.StatusMessage = res.ErrorMessage ?? "Rate limit reached. Add a token in Settings.";
            Save();
            return source;
        }

        if (!string.IsNullOrWhiteSpace(res.ErrorMessage))
        {
            source.StatusMessage = res.ErrorMessage.Contains("404", StringComparison.Ordinal)
                ? "Repository not found (404). It may have been renamed or deleted."
                : res.ErrorMessage;
            Save();
            return source;
        }

        var eligible = source.IncludePreReleases
            ? res.Versions
            : res.Versions.Where(v => v.Stream == UpdateStream.Stable).ToList();

        var latest = eligible.FirstOrDefault();
        if (latest == null)
        {
            source.StatusMessage = source.IncludePreReleases
                ? "No releases published in this repository."
                : "No stable releases found (enable 'Include pre-releases' to check betas/nightlies).";
            Save();
            return source;
        }

        source.LatestVersion = latest.Version;
        source.LatestReleaseId = latest.ReleaseId;
        source.LatestPublishedAt = latest.ReleaseDate;
        source.AvailableVariants = latest.Variants;

        var (selected, reason) = SelectBestWindowsAsset(
            latest.Variants,
            GetCurrentMachineArch(),
            source.FileNameFilter,
            source.PreferredAssetPattern,
            source.PreferredAssetFileName,
            latest.Version);

        source.SelectedVariant = selected;
        source.SelectedDownloadUrl = selected?.Url ?? "#";
        source.SelectedRuleReason = reason;
        source.StatusMessage = selected != null
            ? $"Latest {latest.Version} ({selected.FileName})"
            : $"Latest {latest.Version}: {reason}";

        Save();
        return source;
    }

    public string ExportJson()
    {
        lock (_lock)
        {
            return JsonSerializer.Serialize(_sources, new JsonSerializerOptions { WriteIndented = true });
        }
    }

    private static bool IsSafeAssetNameOrPattern(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            Path.IsPathRooted(trimmed))
        {
            return false;
        }
        return trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    public (int ImportedCount, int SkippedCount) ImportJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || System.Text.Encoding.UTF8.GetByteCount(json) > MaxImportBytes)
            return (0, 0);

        List<OrbitSource>? items;
        try
        {
            items = JsonSerializer.Deserialize<List<OrbitSource>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return (0, 0);
        }

        if (items == null) return (0, 0);

        int imported = 0, skipped = 0;
        foreach (var item in items.Take(MaxImportEntries))
        {
            var (ok, added, _) = AddOrUpdateSource(
                item.NormalizedUrl,
                item.Name,
                item.IncludePreReleases,
                item.FileNameFilter,
                item.CheckIntervalHours);
            if (ok && added != null)
            {
                if (IsSafeAssetNameOrPattern(item.PreferredAssetFileName))
                    added.PreferredAssetFileName = item.PreferredAssetFileName!.Trim();
                if (IsSafeAssetNameOrPattern(item.PreferredAssetPattern))
                    added.PreferredAssetPattern = item.PreferredAssetPattern!.Trim();
                if (!string.IsNullOrWhiteSpace(item.InstalledVersion) && item.InstalledVersion.Length <= 64)
                    added.InstalledVersion = item.InstalledVersion.Trim();
                imported++;
            }
            else
            {
                skipped++;
            }
        }

        if (items.Count > MaxImportEntries)
            skipped += items.Count - MaxImportEntries;

        Save();
        return (imported, skipped);
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_storePath)) return;
            var json = File.ReadAllText(_storePath);
            var list = JsonSerializer.Deserialize<List<OrbitSource>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (list == null) return;

            foreach (var item in list)
            {
                if (TryNormalizeRepoUrl(item.NormalizedUrl, out _, out _, out _, out _))
                    _sources.Add(item);
            }
        }
        catch (Exception ex)
        {
            _log?.LogError("Failed to load Orbit sources", ex);
        }
    }

    private void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(_sources, new JsonSerializerOptions { WriteIndented = true });
            BackgroundTaskService.AtomicWriteText(_storePath, json);
        }
        catch (Exception ex)
        {
            _log?.LogError("Failed to save Orbit sources", ex);
        }
    }
}
