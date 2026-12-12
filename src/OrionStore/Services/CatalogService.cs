using OrionStore.Models;

namespace OrionStore.Services;

public interface ICatalogService
{
    Task<CatalogLoadResult> LoadCatalogAsync(CancellationToken ct = default);
}

public sealed class CatalogService : ICatalogService
{
    private static readonly (string Name, string ConfigUrl, string AppsUrl)[] Sources =
    [
        ("GitHub", "https://raw.githubusercontent.com/RookieEnough/Orion-Data/main/config.json", "https://raw.githubusercontent.com/RookieEnough/Orion-Data/main/apps.json"),
        ("GitLab", "https://gitlab.com/RookieEnough/Orion-Data/-/raw/main/config.json", "https://gitlab.com/RookieEnough/Orion-Data/-/raw/main/apps.json"),
        ("Codeberg", "https://codeberg.org/RookieEnough/Orion-Data/raw/branch/main/config.json", "https://codeberg.org/RookieEnough/Orion-Data/raw/branch/main/apps.json"),
        ("jsDelivr", "https://cdn.jsdelivr.net/gh/RookieEnough/Orion-Data@main/config.json", "https://cdn.jsdelivr.net/gh/RookieEnough/Orion-Data@main/apps.json")
    ];

    private readonly HttpClient _http;
    private readonly string _cacheDir;

    public CatalogService(HttpClient http, string? cacheDir = null)
    {
        _http = http;
        _cacheDir = cacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Cache");
    }

    private string AppsCachePath => Path.Combine(_cacheDir, "cached_apps.json");
    private string ConfigCachePath => Path.Combine(_cacheDir, "cached_config.json");

    public async Task<CatalogLoadResult> LoadCatalogAsync(CancellationToken ct = default)
    {
        foreach (var (name, configUrl, fallbackAppsUrl) in Sources)
        {
            try
            {
                var configJson = await _http.GetStringAsync(configUrl, ct);
                var config = CatalogParser.ParseConfig(configJson);
                var appsUrl = !string.IsNullOrWhiteSpace(config?.AppsJsonUrl)
                    ? config.AppsJsonUrl
                    : fallbackAppsUrl;

                var appsJson = await _http.GetStringAsync(appsUrl, ct);
                var apps = CatalogParser.ParseApps(appsJson);
                if (apps.Count == 0) continue;

                await SaveCacheAsync(appsJson, configJson, ct);
                return new CatalogLoadResult
                {
                    Apps = apps,
                    Config = config,
                    IsFromCache = false,
                    SourceName = name
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Try next mirror source
            }
        }

        // Offline fallback: load last good cached catalog
        return await LoadFromCacheAsync(ct);
    }

    private async Task SaveCacheAsync(string appsJson, string configJson, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            await File.WriteAllTextAsync(AppsCachePath, appsJson, ct);
            await File.WriteAllTextAsync(ConfigCachePath, configJson, ct);
        }
        catch
        {
            // Non-fatal cache write failure
        }
    }

    private async Task<CatalogLoadResult> LoadFromCacheAsync(CancellationToken ct)
    {
        try
        {
            if (File.Exists(AppsCachePath))
            {
                var appsJson = await File.ReadAllTextAsync(AppsCachePath, ct);
                var configJson = File.Exists(ConfigCachePath)
                    ? await File.ReadAllTextAsync(ConfigCachePath, ct)
                    : string.Empty;

                var apps = CatalogParser.ParseApps(appsJson);
                var config = CatalogParser.ParseConfig(configJson);
                if (apps.Count > 0)
                {
                    return new CatalogLoadResult
                    {
                        Apps = apps,
                        Config = config,
                        IsFromCache = true,
                        SourceName = "Offline Cache"
                    };
                }
            }
        }
        catch
        {
            // Cache unreadable
        }

        return new CatalogLoadResult
        {
            Apps = [],
            IsFromCache = true,
            SourceName = "Offline",
            ErrorMessage = "Unable to reach catalog mirrors and no cached catalog is available."
        };
    }
}
