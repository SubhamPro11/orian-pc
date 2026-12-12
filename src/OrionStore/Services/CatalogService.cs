using OrionStore.Models;

namespace OrionStore.Services;

public interface ICatalogService
{
    Task<CatalogLoadResult?> LoadCachedCatalogAsync(CancellationToken ct = default);
    Task<CatalogLoadResult> LoadCatalogAsync(CancellationToken ct = default);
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

    public CatalogService(
        HttpClient http,
        ILogService? log = null,
        string? cacheDir = null,
        ICatalogSignatureService? signatureService = null)
    {
        _http = http;
        _log = log;
        _signatureService = signatureService;
        _cacheDir = cacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Cache");
    }

    private string AppsCachePath => Path.Combine(_cacheDir, "cached_apps.json");
    private string ConfigCachePath => Path.Combine(_cacheDir, "cached_config.json");
    private string AdminAppsCachePath => Path.Combine(_cacheDir, "admin_apps.json");
    private string AdminConfigCachePath => Path.Combine(_cacheDir, "admin_config.json");
    private string AdminSigCachePath => Path.Combine(_cacheDir, "admin_catalog.sig.json");

    public async Task<CatalogLoadResult?> LoadCachedCatalogAsync(CancellationToken ct = default)
    {
        try
        {
            if (!File.Exists(AppsCachePath)) return null;

            var appsJson = await File.ReadAllTextAsync(AppsCachePath, ct);
            var configJson = File.Exists(ConfigCachePath)
                ? await File.ReadAllTextAsync(ConfigCachePath, ct)
                : string.Empty;

            var apps = CatalogParser.ParseApps(appsJson);
            if (apps.Count == 0) return null;

            var config = CatalogParser.ParseConfig(configJson);
            (apps, config) = ApplyCachedAdminOverlay(apps, config);

            return new CatalogLoadResult
            {
                Apps = apps,
                Config = config,
                IsFromCache = true,
                SourceName = "Offline Cache"
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogError("Failed to read cached catalog", ex);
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
                    (apps, config) = await FetchAndApplyAdminOverlayAsync(apps, config, ct);
                    _log?.LogInfo($"Catalog loaded from '{name}' ({apps.Count} apps).");
                    return new CatalogLoadResult
                    {
                        Apps = apps,
                        Config = config,
                        IsFromCache = false,
                        SourceName = name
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

    private async Task<(List<AppItem> Apps, StoreConfig? Config)> FetchAndApplyAdminOverlayAsync(
        List<AppItem> baseApps,
        StoreConfig? baseConfig,
        CancellationToken ct)
    {
        if (_signatureService == null) return (baseApps, baseConfig);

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
                return MergeAdminOverlay(baseApps, baseConfig, adminAppsJson, adminConfigJson);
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

    private (List<AppItem> Apps, StoreConfig? Config) ApplyCachedAdminOverlay(List<AppItem> baseApps, StoreConfig? baseConfig)
    {
        if (_signatureService == null) return (baseApps, baseConfig);
        if (!File.Exists(AdminAppsCachePath) || !File.Exists(AdminConfigCachePath) || !File.Exists(AdminSigCachePath))
            return (baseApps, baseConfig);

        try
        {
            var adminAppsJson = File.ReadAllText(AdminAppsCachePath);
            var adminConfigJson = File.ReadAllText(AdminConfigCachePath);
            var sigJson = File.ReadAllText(AdminSigCachePath);

            var verify = _signatureService.VerifyCatalog(adminAppsJson, adminConfigJson, sigJson);
            if (!verify.IsValid)
            {
                _log?.LogError($"Rejected cached admin catalog: {verify.Reason}");
                return (baseApps, baseConfig);
            }

            return MergeAdminOverlay(baseApps, baseConfig, adminAppsJson, adminConfigJson);
        }
        catch
        {
            return (baseApps, baseConfig);
        }
    }

    public static (List<AppItem> Apps, StoreConfig? Config) MergeAdminOverlay(
        List<AppItem> baseApps,
        StoreConfig? baseConfig,
        string adminAppsJson,
        string adminConfigJson)
    {
        var adminApps = CatalogParser.ParseApps(adminAppsJson);
        var byId = new Dictionary<string, AppItem>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (var app in baseApps)
        {
            if (app.Hidden) continue;
            if (!byId.ContainsKey(app.Id)) order.Add(app.Id);
            byId[app.Id] = app;
        }

        foreach (var adm in adminApps)
        {
            if (adm.Hidden)
            {
                byId.Remove(adm.Id);
                continue;
            }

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

        return (mergedApps, mergedCfg);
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
