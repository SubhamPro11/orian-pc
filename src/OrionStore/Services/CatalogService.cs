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

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMilliseconds(250)
    ];

    private readonly HttpClient _http;
    private readonly ILogService? _log;
    private readonly string _cacheDir;

    public CatalogService(HttpClient http, ILogService? log = null, string? cacheDir = null)
    {
        _http = http;
        _log = log;
        _cacheDir = cacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Cache");
    }

    private string AppsCachePath => Path.Combine(_cacheDir, "cached_apps.json");
    private string ConfigCachePath => Path.Combine(_cacheDir, "cached_config.json");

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

            return new CatalogLoadResult
            {
                Apps = apps,
                Config = CatalogParser.ParseConfig(configJson),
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
