using System.Collections.Concurrent;
using System.IO.Compression;
using OrionStore.Models;

namespace OrionStore.Services;

public interface ICatalogService
{
    Task<CatalogLoadResult?> LoadCachedCatalogAsync(CancellationToken ct = default);
    Task<CatalogLoadResult> LoadCatalogAsync(CancellationToken ct = default);
    Task<List<AppItem>> LoadSearchIndexAsync(CancellationToken ct = default);
}

public sealed class CatalogService : ICatalogService
{
    private static readonly (string Name, string ConfigUrl, string AppsUrl)[] Sources =
    [
        ("GitHub", "https://raw.githubusercontent.com/RookieEnough/Orion-Data/main/config.json", "https://raw.githubusercontent.com/RookieEnough/Orion-Data/main/apps.json"),
        ("jsDelivr", "https://cdn.jsdelivr.net/gh/RookieEnough/Orion-Data@main/config.json", "https://cdn.jsdelivr.net/gh/RookieEnough/Orion-Data@main/apps.json")
    ];

    private static readonly (string Name, string BaseUrl)[] AdminOverlaySources =
    [
        ("GitHub", "https://raw.githubusercontent.com/SubhamPro11/orian-pc/main/catalog"),
        ("jsDelivr", "https://cdn.jsdelivr.net/gh/SubhamPro11/orian-pc@main/catalog")
    ];

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMilliseconds(250)
    ];

    private readonly HttpClient _http;
    private readonly ILogService? _log;
    private readonly ICatalogSignatureService? _signatureService;
    private readonly string _cacheDir;
    private readonly string _embeddedSnapshotPath;
    private readonly ConcurrentDictionary<string, Task<List<AppItem>>> _inflightShards = new(StringComparer.OrdinalIgnoreCase);
    private Task<List<AppItem>>? _inflightSearchIndex;

    public CatalogService(
        HttpClient http,
        ILogService? log = null,
        string? cacheDir = null,
        ICatalogSignatureService? signatureService = null,
        string? embeddedSnapshotPath = null)
    {
        _http = http;
        _log = log;
        _signatureService = signatureService;
        _cacheDir = cacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Cache");
        _embeddedSnapshotPath = embeddedSnapshotPath ?? Path.Combine(
            AppContext.BaseDirectory,
            "Assets",
            "local_apps.json.gz");
    }

    public const int MaxSearchIndexCompressedBytes = 2 * 1024 * 1024;
    public const int MaxSearchIndexEntries = 2000;

    private static readonly HashSet<string> AllowedIndexHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "gitlab.com",
        "codeberg.org"
    };

    private string AppsCachePath => Path.Combine(_cacheDir, "cached_apps.json");
    private string ConfigCachePath => Path.Combine(_cacheDir, "cached_config.json");
    private string AdminAppsCachePath => Path.Combine(_cacheDir, "admin_apps.json");
    private string AdminConfigCachePath => Path.Combine(_cacheDir, "admin_config.json");
    private string AdminSigCachePath => Path.Combine(_cacheDir, "admin_catalog.sig.json");
    private string SearchIndexGzPath => Path.Combine(_cacheDir, "search_index.json.gz");
    private string SearchIndexSigPath => Path.Combine(_cacheDir, "search_index.sig.json");
    private string SearchIndexCheckedPath => Path.Combine(_cacheDir, "search_index_checked.txt");

    public Task<CatalogLoadResult?> LoadCachedCatalogAsync(CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            CatalogLoadResult? diskResult = null;
            DateTimeOffset? diskTimeUtc = null;

            try
            {
                if (File.Exists(AppsCachePath))
                {
                    var appsJson = await File.ReadAllTextAsync(AppsCachePath, ct).ConfigureAwait(false);
                    var configJson = File.Exists(ConfigCachePath)
                        ? await File.ReadAllTextAsync(ConfigCachePath, ct).ConfigureAwait(false)
                        : string.Empty;

                    var apps = CatalogParser.ParseApps(appsJson);
                    if (apps.Count > 0)
                    {
                        var config = CatalogParser.ParseConfig(configJson);
                        var (mergedApps, mergedConfig, hiddenIds) = ApplyCachedAdminOverlay(apps, config);
                        diskTimeUtc = File.GetLastWriteTimeUtc(AppsCachePath);

                        diskResult = new CatalogLoadResult
                        {
                            Apps = mergedApps,
                            Config = mergedConfig,
                            HiddenIds = hiddenIds,
                            IsFromCache = true,
                            SourceName = "Offline Cache",
                            UpdatedAtUtc = diskTimeUtc
                        };
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.LogError("Failed to read cached catalog", ex);
            }

            // A newer disk cache always wins over the embedded snapshot.
            var snapshotTimeUtc = GetEmbeddedSnapshotBuiltAtUtc();
            if (diskResult != null && (snapshotTimeUtc == null || diskTimeUtc >= snapshotTimeUtc))
            {
                return diskResult;
            }

            var snapshotResult = await LoadEmbeddedSnapshotAsync(ct).ConfigureAwait(false);
            return snapshotResult ?? diskResult;
        }, ct);
    }

    private DateTimeOffset? GetEmbeddedSnapshotBuiltAtUtc()
    {
        if (!File.Exists(_embeddedSnapshotPath)) return null;
        try
        {
            var metaPath = Path.Combine(Path.GetDirectoryName(_embeddedSnapshotPath) ?? string.Empty, "local_apps.meta.json");
            if (File.Exists(metaPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(metaPath));
                if (doc.RootElement.TryGetProperty("builtAtUtc", out var prop) &&
                    DateTimeOffset.TryParse(prop.GetString(), out var parsed))
                {
                    return parsed.ToUniversalTime();
                }
            }
        }
        catch { }
        return File.GetLastWriteTimeUtc(_embeddedSnapshotPath);
    }

    public async Task<CatalogLoadResult?> LoadEmbeddedSnapshotAsync(CancellationToken ct = default)
    {
        try
        {
            if (!File.Exists(_embeddedSnapshotPath)) return null;
            await using var fs = File.OpenRead(_embeddedSnapshotPath);
            await using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var reader = new StreamReader(gz);
            var json = await reader.ReadToEndAsync(ct);
            var apps = CatalogParser.ParseApps(json);
            if (apps.Count == 0) return null;

            return new CatalogLoadResult
            {
                Apps = apps,
                IsFromCache = true,
                SourceName = "Embedded Snapshot",
                UpdatedAtUtc = GetEmbeddedSnapshotBuiltAtUtc() ?? File.GetLastWriteTimeUtc(_embeddedSnapshotPath)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogError("Failed to load embedded catalog snapshot", ex);
            return null;
        }
    }

    public async Task<CatalogLoadResult> LoadCatalogAsync(CancellationToken ct = default)
    {
        for (int attempt = 0; attempt <= RetryDelays.Length; attempt++)
        {
            foreach (var (name, configUrl, fallbackAppsUrl) in Sources)
            {
                try
                {
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptCts.CancelAfter(TimeSpan.FromSeconds(name == "GitHub" ? 6 : 15));

                    var configJson = await _http.GetStringAsync(configUrl, attemptCts.Token);
                    var config = CatalogParser.ParseConfig(configJson);
                    var appsUrl = name == "GitHub" && !string.IsNullOrWhiteSpace(config?.AppsJsonUrl)
                        ? config.AppsJsonUrl
                        : fallbackAppsUrl;

                    var appsJson = await _http.GetStringAsync(appsUrl, attemptCts.Token);
                    var apps = CatalogParser.ParseApps(appsJson);
                    if (apps.Count == 0)
                    {
                        _log?.LogError($"Catalog source '{name}' returned 0 valid apps (bad or empty JSON).");
                        continue;
                    }

                    await SaveCacheAsync(appsJson, configJson, ct);
                    var (mergedApps, mergedConfig, hiddenIds) = await FetchAndApplyAdminOverlayAsync(apps, config, ct);
                    _log?.LogInfo($"Catalog loaded from '{name}' ({mergedApps.Count} apps).");
                    return new CatalogLoadResult
                    {
                        Apps = mergedApps,
                        Config = mergedConfig,
                        HiddenIds = hiddenIds,
                        IsFromCache = false,
                        SourceName = name,
                        UpdatedAtUtc = DateTimeOffset.UtcNow
                    };
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log?.LogError($"Catalog fetch failed on '{name}' (attempt {attempt + 1})", ex);
                }
            }

            if (attempt < RetryDelays.Length)
            {
                await Task.Delay(RetryDelays[attempt], ct);
            }
        }

        // Offline / failure fallback: load last good cached catalog
        var cached = await LoadCachedCatalogAsync(ct);
        if (cached != null) return cached;

        return new CatalogLoadResult
        {
            Apps = [],
            IsFromCache = true,
            SourceName = "Offline",
            ErrorMessage = "Couldn't load the catalog. Check your connection."
        };
    }

    private async Task<(List<AppItem> Apps, StoreConfig? Config, HashSet<string> HiddenIds)> FetchAndApplyAdminOverlayAsync(
        List<AppItem> baseApps,
        StoreConfig? baseConfig,
        CancellationToken ct)
    {
        if (_signatureService == null) return (baseApps, baseConfig, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        foreach (var (name, baseUrl) in AdminOverlaySources)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(name == "GitHub" ? 5 : 10));

                var sigJson = await _http.GetStringAsync($"{baseUrl}/catalog.sig.json", cts.Token);
                var adminAppsJson = await _http.GetStringAsync($"{baseUrl}/apps.json", cts.Token);
                var adminConfigJson = await _http.GetStringAsync($"{baseUrl}/config.json", cts.Token);

                var verify = _signatureService.VerifyCatalog(adminAppsJson, adminConfigJson, sigJson);
                if (!verify.IsValid)
                {
                    _log?.LogError($"Rejected admin catalog from '{name}': {verify.Reason}");
                    return ApplyCachedAdminOverlay(baseApps, baseConfig);
                }

                await SaveAdminCacheAsync(adminAppsJson, adminConfigJson, sigJson, ct);
                return MergeAdminOverlayWithHidden(baseApps, baseConfig, adminAppsJson, adminConfigJson);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Try next mirror or fallback to verified cache
            }
        }

        return ApplyCachedAdminOverlay(baseApps, baseConfig);
    }

    private (List<AppItem> Apps, StoreConfig? Config, HashSet<string> HiddenIds) ApplyCachedAdminOverlay(List<AppItem> baseApps, StoreConfig? baseConfig)
    {
        var emptyHidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_signatureService == null) return (baseApps, baseConfig, emptyHidden);
        if (!File.Exists(AdminAppsCachePath) || !File.Exists(AdminConfigCachePath) || !File.Exists(AdminSigCachePath))
            return (baseApps, baseConfig, emptyHidden);

        try
        {
            var adminAppsJson = File.ReadAllText(AdminAppsCachePath);
            var adminConfigJson = File.ReadAllText(AdminConfigCachePath);
            var sigJson = File.ReadAllText(AdminSigCachePath);

            var verify = _signatureService.VerifyCatalog(adminAppsJson, adminConfigJson, sigJson);
            if (!verify.IsValid)
            {
                _log?.LogError($"Rejected cached admin catalog: {verify.Reason}");
                return (baseApps, baseConfig, emptyHidden);
            }

            return MergeAdminOverlayWithHidden(baseApps, baseConfig, adminAppsJson, adminConfigJson);
        }
        catch
        {
            return (baseApps, baseConfig, emptyHidden);
        }
    }

    public static (List<AppItem> Apps, StoreConfig? Config) MergeAdminOverlay(
        List<AppItem> baseApps,
        StoreConfig? baseConfig,
        string adminAppsJson,
        string adminConfigJson)
    {
        var (apps, cfg, _) = MergeAdminOverlayWithHidden(baseApps, baseConfig, adminAppsJson, adminConfigJson);
        return (apps, cfg);
    }

    public static (List<AppItem> Apps, StoreConfig? Config, HashSet<string> HiddenIds) MergeAdminOverlayWithHidden(
        List<AppItem> baseApps,
        StoreConfig? baseConfig,
        string adminAppsJson,
        string adminConfigJson)
    {
        var adminApps = CatalogParser.ParseApps(adminAppsJson);
        var byId = new Dictionary<string, AppItem>(StringComparer.OrdinalIgnoreCase);
        var hiddenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (var app in baseApps)
        {
            if (app.Hidden)
            {
                hiddenIds.Add(app.Id);
                continue;
            }
            if (!byId.ContainsKey(app.Id)) order.Add(app.Id);
            byId[app.Id] = app;
        }

        foreach (var adm in adminApps)
        {
            if (adm.Hidden)
            {
                hiddenIds.Add(adm.Id);
                byId.Remove(adm.Id);
                continue;
            }

            hiddenIds.Remove(adm.Id);
            if (!byId.ContainsKey(adm.Id)) order.Add(adm.Id);
            byId[adm.Id] = adm;
        }

        var mergedApps = order.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        var adminCfg = CatalogParser.ParseConfig(adminConfigJson);
        var mergedCfg = baseConfig;
        if (adminCfg != null)
        {
            mergedCfg = new StoreConfig
            {
                AppsJsonUrl = string.IsNullOrWhiteSpace(adminCfg.AppsJsonUrl) ? baseConfig?.AppsJsonUrl ?? string.Empty : adminCfg.AppsJsonUrl,
                MirrorJsonUrl = adminCfg.MirrorJsonUrl ?? baseConfig?.MirrorJsonUrl,
                MaintenanceMode = adminCfg.MaintenanceMode || (baseConfig?.MaintenanceMode ?? false),
                MaintenanceMessage = adminCfg.MaintenanceMessage ?? baseConfig?.MaintenanceMessage,
                Announcement = adminCfg.Announcement ?? baseConfig?.Announcement,
                Notice = adminCfg.Notice ?? baseConfig?.Notice,
                MinStoreVersion = adminCfg.MinStoreVersion ?? baseConfig?.MinStoreVersion,
                LatestStoreVersion = adminCfg.LatestStoreVersion ?? baseConfig?.LatestStoreVersion,
                StoreDownloadUrl = adminCfg.StoreDownloadUrl ?? baseConfig?.StoreDownloadUrl,
                SupportEmail = adminCfg.SupportEmail ?? baseConfig?.SupportEmail
            };
        }

        return (mergedApps, mergedCfg, hiddenIds);
    }

    public static int MergeShardApps(
        IList<AppItem> target,
        IEnumerable<AppItem> shardApps,
        IReadOnlySet<string> hiddenIds,
        IList<string>? categories = null)
    {
        var existingIds = new HashSet<string>(target.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var app in shardApps)
        {
            if (hiddenIds.Contains(app.Id) || existingIds.Contains(app.Id))
                continue;

            existingIds.Add(app.Id);
            target.Add(app);
            if (categories != null && !string.IsNullOrWhiteSpace(app.Category) && !categories.Contains(app.Category))
                categories.Add(app.Category);
            added++;
        }
        return added;
    }

    public static List<AppItem> ValidateSearchIndexApps(IEnumerable<AppItem> apps, ILogService? log = null)
    {
        var validated = new List<AppItem>();
        foreach (var app in apps)
        {
            if (validated.Count >= MaxSearchIndexEntries)
            {
                log?.LogInfo($"Search index entry cap ({MaxSearchIndexEntries}) reached; remaining entries ignored.");
                break;
            }

            if (app.Platform != PlatformType.PC)
                continue;

            if (string.IsNullOrWhiteSpace(app.Id) || app.Id.Length > 128 ||
                string.IsNullOrWhiteSpace(app.Name) || app.Name.Length > 128 ||
                app.Author.Length > 128 ||
                app.Description.Length > 2000 ||
                app.Version.Length > 64 ||
                app.Category.Length > 64 ||
                app.Tags.Count > 20 ||
                app.Screenshots.Count > 20)
            {
                continue;
            }

            if (!Uri.TryCreate(app.RepoUrl, UriKind.Absolute, out var repoUri) ||
                !repoUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                !AllowedIndexHosts.Contains(repoUri.Host))
            {
                continue;
            }

            validated.Add(app);
        }
        return validated;
    }

    public async Task<List<AppItem>> LoadSearchIndexAsync(CancellationToken ct = default)
    {
        var task = _inflightSearchIndex;
        if (task == null)
        {
            task = LoadSearchIndexInternalAsync(ct);
            _inflightSearchIndex = task;
        }
        try
        {
            return await task;
        }
        finally
        {
            if (ReferenceEquals(_inflightSearchIndex, task))
                _inflightSearchIndex = null;
        }
    }

    private async Task<List<AppItem>> LoadSearchIndexInternalAsync(CancellationToken ct)
    {
        try
        {
            if (_signatureService == null)
            {
                _log?.LogInfo("Search index skipped: signature verification service is not configured.");
                return [];
            }

            // Fetch at most daily when a verified cached index already exists.
            var checkedRecently = false;
            if (File.Exists(SearchIndexCheckedPath) && File.Exists(SearchIndexGzPath) && File.Exists(SearchIndexSigPath))
            {
                if (DateTimeOffset.TryParse(await File.ReadAllTextAsync(SearchIndexCheckedPath, ct), out var lastChecked) &&
                    DateTimeOffset.UtcNow - lastChecked < TimeSpan.FromHours(24))
                {
                    checkedRecently = true;
                }
            }

            if (!checkedRecently)
            {
                foreach (var (name, baseUrl) in AdminOverlaySources)
                {
                    try
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        cts.CancelAfter(TimeSpan.FromSeconds(name == "GitHub" ? 6 : 12));

                        var sigJson = await _http.GetStringAsync($"{baseUrl}/search_index.sig.json", cts.Token);
                        var gzBytes = await _http.GetByteArrayAsync($"{baseUrl}/search_index.json.gz", cts.Token);

                        if (gzBytes.Length > MaxSearchIndexCompressedBytes)
                        {
                            _log?.LogError($"Rejected search index from '{name}': exceeds {MaxSearchIndexCompressedBytes} bytes.");
                            continue;
                        }

                        var verify = _signatureService.VerifySearchIndex(gzBytes, sigJson);
                        if (!verify.IsValid)
                        {
                            _log?.LogError($"Rejected search index from '{name}': {verify.Reason}");
                            continue;
                        }

                        var apps = DecompressAndValidateIndex(gzBytes);
                        if (apps.Count == 0)
                        {
                            _log?.LogInfo($"Search index from '{name}' contained 0 valid apps.");
                            continue;
                        }

                        Directory.CreateDirectory(_cacheDir);
                        await File.WriteAllBytesAsync(SearchIndexGzPath, gzBytes, ct);
                        BackgroundTaskService.AtomicWriteText(SearchIndexSigPath, sigJson);
                        BackgroundTaskService.AtomicWriteText(SearchIndexCheckedPath, DateTimeOffset.UtcNow.ToString("o"));
                        return apps;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _log?.LogInfo($"Search index fetch skipped on '{name}': {ex.Message}");
                    }
                }
            }

            if (File.Exists(SearchIndexGzPath) && File.Exists(SearchIndexSigPath))
            {
                var gzBytes = await File.ReadAllBytesAsync(SearchIndexGzPath, ct);
                var sigJson = await File.ReadAllTextAsync(SearchIndexSigPath, ct);
                if (gzBytes.Length <= MaxSearchIndexCompressedBytes)
                {
                    var verify = _signatureService.VerifySearchIndex(gzBytes, sigJson);
                    if (verify.IsValid)
                    {
                        return DecompressAndValidateIndex(gzBytes);
                    }
                    _log?.LogError($"Rejected cached search index: {verify.Reason}");
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogError("Search index load failed cleanly", ex);
        }

        return [];
    }

    private List<AppItem> DecompressAndValidateIndex(byte[] gzBytes)
    {
        using var ms = new MemoryStream(gzBytes);
        using var gz = new GZipStream(ms, CompressionMode.Decompress);
        using var reader = new StreamReader(gz);
        var json = reader.ReadToEnd();
        return ValidateSearchIndexApps(CatalogParser.ParseApps(json), _log);
    }

    public static string FormatFreshness(DateTimeOffset? updatedAtUtc, string sourceName, DateTimeOffset? nowUtc = null)
    {
        if (sourceName == "Embedded Snapshot")
        {
            return updatedAtUtc.HasValue
                ? $"Embedded offline snapshot (built {updatedAtUtc.Value:yyyy-MM-dd})"
                : "Embedded offline snapshot";
        }
        if (updatedAtUtc == null)
            return "Not yet refreshed";

        var age = (nowUtc ?? DateTimeOffset.UtcNow) - updatedAtUtc.Value;
        if (age.TotalMinutes < 1) return "Updated just now";
        if (age.TotalHours < 1) return $"Updated {(int)age.TotalMinutes} minute(s) ago";
        if (age.TotalDays < 1) return $"Updated {(int)age.TotalHours} hour(s) ago";
        return $"Updated {(int)age.TotalDays} day(s) ago";
    }

    private async Task SaveAdminCacheAsync(string appsJson, string configJson, string sigJson, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            await File.WriteAllTextAsync(AdminAppsCachePath, appsJson, ct);
            await File.WriteAllTextAsync(AdminConfigCachePath, configJson, ct);
            await File.WriteAllTextAsync(AdminSigCachePath, sigJson, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogError("Failed to write admin catalog cache", ex);
        }
    }

    private async Task SaveCacheAsync(string appsJson, string configJson, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            await File.WriteAllTextAsync(AppsCachePath, appsJson, ct);
            await File.WriteAllTextAsync(ConfigCachePath, configJson, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogError("Failed to write catalog cache", ex);
        }
    }
}
