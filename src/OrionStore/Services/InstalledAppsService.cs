using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using OrionStore.Models;
using Windows.Management.Deployment;

namespace OrionStore.Services;

public interface IInstalledAppsService
{
    Task<List<InstalledAppInfo>> GetInstalledAppsAsync(CancellationToken ct = default);
    List<UpdateItem> FindAvailableUpdates(IEnumerable<AppItem> catalogApps, IEnumerable<InstalledAppInfo> installedApps);
    List<(AppItem CatalogApp, InstalledAppInfo InstalledApp)> FindCatalogMatches(IEnumerable<AppItem> catalogApps, IEnumerable<InstalledAppInfo> installedApps);
    Task<bool> UninstallAsync(InstalledAppInfo app, CancellationToken ct = default);
}

public sealed class InstalledAppsService : IInstalledAppsService
{
    private readonly string _portableDbPath;

    public InstalledAppsService(string? portableDbPath = null)
    {
        _portableDbPath = portableDbPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "installed_portable.json");
    }

    public Task<List<InstalledAppInfo>> GetInstalledAppsAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var apps = new List<InstalledAppInfo>();

            // 1. Portable apps tracked by OrionStore
            if (File.Exists(_portableDbPath))
            {
                try
                {
                    var json = File.ReadAllText(_portableDbPath);
                    var portable = JsonSerializer.Deserialize<List<InstalledAppInfo>>(json);
                    if (portable != null) apps.AddRange(portable);
                }
                catch
                {
                    // Ignore corrupt portable DB
                }
            }

            // 2. Windows Registry (HKLM, HKLM WOW6432Node, HKCU)
            ReadRegistryUninstallKeys(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", "Registry (HKLM)", apps);
            ReadRegistryUninstallKeys(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", "Registry (WOW64)", apps);
            ReadRegistryUninstallKeys(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", "Registry (HKCU)", apps);

            // 3. WinRT / MSIX packages
            try
            {
                var pm = new PackageManager();
                foreach (var pkg in pm.FindPackagesForUser(string.Empty))
                {
                    if (pkg.IsFramework || string.IsNullOrWhiteSpace(pkg.DisplayName)) continue;
                    var v = pkg.Id.Version;
                    apps.Add(new InstalledAppInfo
                    {
                        Id = pkg.Id.Name,
                        DisplayName = pkg.DisplayName,
                        DisplayVersion = $"{v.Major}.{v.Minor}.{v.Build}",
                        Source = "MSIX",
                        PackageFullName = pkg.Id.FullName
                    });
                }
            }
            catch
            {
                // PackageManager may be unavailable in restricted test environments
            }

            return apps
                .GroupBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);
    }

    public List<(AppItem CatalogApp, InstalledAppInfo InstalledApp)> FindCatalogMatches(
        IEnumerable<AppItem> catalogApps,
        IEnumerable<InstalledAppInfo> installedApps)
    {
        var installedList = installedApps.ToList();
        var matches = new List<(AppItem, InstalledAppInfo)>();

        foreach (var app in catalogApps.Where(a => a.Platform == PlatformType.PC))
        {
            var match = installedList.FirstOrDefault(i => IsAppMatch(app, i));
            if (match != null)
            {
                matches.Add((app, match));
            }
        }

        return matches;
    }

    public List<UpdateItem> FindAvailableUpdates(IEnumerable<AppItem> catalogApps, IEnumerable<InstalledAppInfo> installedApps)
    {
        var updates = new List<UpdateItem>();

        foreach (var (app, match) in FindCatalogMatches(catalogApps, installedApps))
        {
            var targetVer = string.IsNullOrWhiteSpace(app.LatestVersion) || app.LatestVersion.Equals("Latest", StringComparison.OrdinalIgnoreCase)
                ? app.Version
                : app.LatestVersion;

            if (string.IsNullOrWhiteSpace(targetVer) || targetVer.Equals("Latest", StringComparison.OrdinalIgnoreCase))
                continue;

            if (VersionService.IsNewer(targetVer, match.DisplayVersion))
            {
                updates.Add(new UpdateItem
                {
                    CatalogApp = app,
                    InstalledApp = match,
                    AvailableVersion = targetVer
                });
            }
        }

        return updates;
    }

    public static bool IsAppMatch(AppItem catalogApp, InstalledAppInfo installed)
    {
        if (!string.IsNullOrWhiteSpace(catalogApp.WinGetId) &&
            !string.IsNullOrWhiteSpace(installed.WinGetId) &&
            string.Equals(catalogApp.WinGetId, installed.WinGetId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(installed.Id, catalogApp.Id, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.IsNullOrWhiteSpace(catalogApp.PackageName) &&
            string.Equals(installed.Id, catalogApp.PackageName, StringComparison.OrdinalIgnoreCase))
            return true;

        var normInstalled = NormalizeDisplayName(installed.DisplayName);
        var normCatalog = NormalizeDisplayName(catalogApp.Name);
        return !string.IsNullOrEmpty(normCatalog) &&
               string.Equals(normInstalled, normCatalog, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeDisplayName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var s = name.Trim();
        // Strip trailing architecture/edition parentheses like "(x64)", "(64-bit)"
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s*\((?:x64|x86|arm64|64-bit|32-bit)\)\s*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        // Strip trailing version numbers like " 26.06" or " v1.2.3"
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+v?\d+(?:\.\d+)+\s*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return s.Trim();
    }

    public async Task<bool> UninstallAsync(InstalledAppInfo app, CancellationToken ct = default)
    {
        if (app.Source == "Portable" && !string.IsNullOrWhiteSpace(app.InstallLocation))
        {
            if (Directory.Exists(app.InstallLocation))
                Directory.Delete(app.InstallLocation, recursive: true);

            if (File.Exists(_portableDbPath))
            {
                var json = await File.ReadAllTextAsync(_portableDbPath, ct);
                var list = JsonSerializer.Deserialize<List<InstalledAppInfo>>(json) ?? [];
                list.RemoveAll(x => string.Equals(x.Id, app.Id, StringComparison.OrdinalIgnoreCase));
                await File.WriteAllTextAsync(_portableDbPath, JsonSerializer.Serialize(list), ct);
            }
            return true;
        }

        if (app.Source == "MSIX" && !string.IsNullOrWhiteSpace(app.PackageFullName))
        {
            var pm = new PackageManager();
            await pm.RemovePackageAsync(app.PackageFullName);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(app.UninstallCommand))
        {
            var (exe, args) = ParseCommand(app.UninstallCommand);
            if (!string.IsNullOrWhiteSpace(exe))
            {
                Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true });
                return true;
            }
        }

        return false;
    }

    private static void ReadRegistryUninstallKeys(RegistryKey root, string subKeyPath, string sourceLabel, List<InstalledAppInfo> target)
    {
        try
        {
            using var key = root.OpenSubKey(subKeyPath);
            if (key == null) return;
            foreach (var name in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(name);
                var displayName = sub?.GetValue("DisplayName") as string;
                if (string.IsNullOrWhiteSpace(displayName)) continue;
                var sysComp = sub?.GetValue("SystemComponent") as int?;
                if (sysComp == 1) continue;

                var installLoc = sub?.GetValue("InstallLocation") as string;
                var displayIcon = CleanIconPath(sub?.GetValue("DisplayIcon") as string, installLoc);

                target.Add(new InstalledAppInfo
                {
                    Id = name,
                    DisplayName = displayName.Trim(),
                    DisplayVersion = (sub?.GetValue("DisplayVersion") as string)?.Trim() ?? string.Empty,
                    Source = sourceLabel,
                    UninstallCommand = sub?.GetValue("UninstallString") as string,
                    InstallLocation = installLoc,
                    DisplayIconPath = displayIcon
                });
            }
        }
        catch
        {
            // Registry access error
        }
    }

    private static string? CleanIconPath(string? rawDisplayIcon, string? installLocation)
    {
        if (!string.IsNullOrWhiteSpace(rawDisplayIcon))
        {
            var path = rawDisplayIcon.Trim().Trim('"');
            var commaIdx = path.LastIndexOf(',');
            if (commaIdx > 0 && int.TryParse(path[(commaIdx + 1)..].Trim(), out _))
            {
                path = path[..commaIdx].Trim().Trim('"');
            }
            if (File.Exists(path)) return path;
        }

        if (!string.IsNullOrWhiteSpace(installLocation) && Directory.Exists(installLocation))
        {
            try
            {
                var exe = Directory.EnumerateFiles(installLocation, "*.exe", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => !Path.GetFileName(f).StartsWith("unins", StringComparison.OrdinalIgnoreCase));
                if (exe != null) return exe;
            }
            catch
            {
                // Ignore restricted directories
            }
        }

        return null;
    }

    private static (string FileName, string Arguments) ParseCommand(string command)
    {
        var trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1)
                return (trimmed[1..endQuote], trimmed[(endQuote + 1)..].Trim());
        }
        var firstSpace = trimmed.IndexOf(' ');
        return firstSpace > 0
            ? (trimmed[..firstSpace], trimmed[(firstSpace + 1)..].Trim())
            : (trimmed, string.Empty);
    }
}
