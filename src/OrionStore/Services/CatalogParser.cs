using System.Text.Json;
using OrionStore.Models;

namespace OrionStore.Services;

public static class CatalogParser
{
    public static PlatformType ParsePlatform(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return PlatformType.Unknown;
        return raw.Trim().ToLowerInvariant() switch
        {
            "pc" or "windows" => PlatformType.PC,
            "android" => PlatformType.Android,
            "tv" => PlatformType.TV,
            _ => PlatformType.Unknown
        };
    }

    public static string SanitizeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "#";
        var trimmed = url.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            return trimmed;
        }
        return "#";
    }

    public static PackageType DeterminePackageType(string? fileNameOrUrl)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrUrl)) return PackageType.Unknown;
        var clean = fileNameOrUrl.Split('?')[0].ToLowerInvariant();
        if (clean.EndsWith(".exe", StringComparison.Ordinal)) return PackageType.Exe;
        if (clean.EndsWith(".msi", StringComparison.Ordinal)) return PackageType.Msi;
        if (clean.EndsWith(".msix", StringComparison.Ordinal) || clean.EndsWith(".msixbundle", StringComparison.Ordinal)) return PackageType.Msix;
        if (clean.EndsWith(".zip", StringComparison.Ordinal)) return PackageType.Zip;
        return PackageType.Unknown;
    }

    public static string DetermineArch(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return "x64";
        var lower = fileName.ToLowerInvariant();
        if (lower.Contains("arm64") || lower.Contains("aarch64")) return "ARM64";
        if (lower.Contains("x86_64") || lower.Contains("amd64") || lower.Contains("win64") || lower.Contains("x64")) return "x64";
        if (lower.Contains("x86") || lower.Contains("win32") || lower.Contains("ia32")) return "x86";
        return "x64";
    }

    public static List<AppItem> ParseApps(string json)
    {
        var result = new List<AppItem>();
        if (string.IsNullOrWhiteSpace(json)) return result;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                try
                {
                    var item = ParseSingleApp(el);
                    if (item != null) result.Add(item);
                }
                catch
                {
                    // Skip malformed catalog entry without crashing
                }
            }
        }
        catch (JsonException)
        {
            // Return empty list if root JSON is malformed
        }

        return result;
    }

    private static AppItem? ParseSingleApp(JsonElement el)
    {
        var id = GetString(el, "id") ?? GetString(el, "packageName");
        var name = GetString(el, "name");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var tags = new List<string>();
        if (el.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in tagsEl.EnumerateArray())
            {
                if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                {
                    tags.Add(t.GetString()!.Trim());
                }
            }
        }

        var screenshots = new List<string>();
        if (el.TryGetProperty("screenshots", out var shotsEl) && shotsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in shotsEl.EnumerateArray())
            {
                if (s.ValueKind == JsonValueKind.String)
                {
                    var sanitized = SanitizeUrl(s.GetString());
                    if (sanitized != "#") screenshots.Add(sanitized);
                }
            }
        }

        var variants = new List<AppVariant>();
        if (el.TryGetProperty("variants", out var varEl) && varEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in varEl.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.Object) continue;
                var url = SanitizeUrl(GetString(v, "url"));
                if (url == "#") continue;
                var arch = GetString(v, "arch") ?? DetermineArch(url);
                long? size = v.TryGetProperty("size", out var szEl) && szEl.ValueKind == JsonValueKind.Number
                    ? szEl.GetInt64()
                    : null;
                variants.Add(new AppVariant
                {
                    Arch = arch,
                    Url = url,
                    FileName = Path.GetFileName(url.Split('?')[0]),
                    SizeBytes = size,
                    PackageType = DeterminePackageType(url)
                });
            }
        }

        return new AppItem
        {
            Id = id.Trim(),
            Name = name.Trim(),
            Description = GetString(el, "description") ?? string.Empty,
            IconUrl = SanitizeUrl(GetString(el, "icon")),
            Version = GetString(el, "version") ?? "Latest",
            LatestVersion = GetString(el, "latestVersion") ?? GetString(el, "version") ?? "Latest",
            DownloadUrl = SanitizeUrl(GetString(el, "downloadUrl")),
            RepoUrl = NullIfEmpty(GetString(el, "repoUrl")),
            GitHubRepo = NullIfEmpty(GetString(el, "githubRepo")),
            GitLabRepo = NullIfEmpty(GetString(el, "gitlabRepo")),
            GitLabDomain = NullIfEmpty(GetString(el, "gitlabDomain")),
            CodebergRepo = NullIfEmpty(GetString(el, "codebergRepo")),
            ReleaseKeyword = NullIfEmpty(GetString(el, "releaseKeyword")),
            PackageName = NullIfEmpty(GetString(el, "packageName")),
            WinGetId = NullIfEmpty(GetString(el, "wingetId")),
            Hidden = el.TryGetProperty("hidden", out var hidEl) && hidEl.ValueKind == JsonValueKind.True,
            Category = GetString(el, "category") ?? "Utility",
            License = GetString(el, "license") ?? string.Empty,
            Tags = tags,
            Platform = ParsePlatform(GetString(el, "platform")),
            Size = GetString(el, "size") ?? string.Empty,
            Author = GetString(el, "author") ?? "Unknown",
            Screenshots = screenshots,
            OfficialSite = NullIfEmpty(GetString(el, "officialSite")),
            Variants = variants
        };
    }

    public static StoreConfig? ParseConfig(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var root = doc.RootElement;

            StoreNotice? notice = null;
            if (root.TryGetProperty("notice", out var nEl) && nEl.ValueKind == JsonValueKind.Object)
            {
                notice = new StoreNotice
                {
                    Id = GetString(nEl, "id") ?? string.Empty,
                    Title = GetString(nEl, "title") ?? string.Empty,
                    Message = GetString(nEl, "message") ?? string.Empty,
                    Show = nEl.TryGetProperty("show", out var showEl) && showEl.ValueKind == JsonValueKind.True
                };
            }

            return new StoreConfig
            {
                AppsJsonUrl = GetString(root, "appsJsonUrl") ?? string.Empty,
                MirrorJsonUrl = NullIfEmpty(GetString(root, "mirrorJsonUrl")),
                MaintenanceMode = root.TryGetProperty("maintenanceMode", out var mmEl) && mmEl.ValueKind == JsonValueKind.True,
                MaintenanceMessage = NullIfEmpty(GetString(root, "maintenanceMessage")),
                Announcement = NullIfEmpty(GetString(root, "announcement")),
                Notice = notice,
                MinStoreVersion = NullIfEmpty(GetString(root, "minStoreVersion")),
                LatestStoreVersion = NullIfEmpty(GetString(root, "latestStoreVersion")),
                StoreDownloadUrl = NullIfEmpty(GetString(root, "storeDownloadUrl")),
                SupportEmail = NullIfEmpty(GetString(root, "supportEmail"))
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return null;
        return val.ValueKind == JsonValueKind.String ? val.GetString() : null;
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
