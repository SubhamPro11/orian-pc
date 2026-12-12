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

    public async Task<List<InstalledAppInfo>> GetInstalledAppsAsync(CancellationToken ct = default)
    {
        var apps = new List<InstalledAppInfo>();

        // 1. Portable apps tracked by OrionStore
        if (File.Exists(_portableDbPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(_portableDbPath, ct);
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
    }

    public List<UpdateItem> FindAvailableUpdates(IEnumerable<AppItem> catalogApps, IEnumerable<InstalledAppInfo> installedApps)
    {
        var installedList = installedApps.ToList();
        var updates = new List<UpdateItem>();

        foreach (var app in catalogApps.Where(a => a.Platform == PlatformType.PC))
        {
            var match = installedList.FirstOrDefault(i =>
                string.Equals(i.Id, app.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(i.DisplayName, app.Name, StringComparison.OrdinalIgnoreCase));
            if (match == null) continue;

            var targetVer = string.IsNullOrWhiteSpace(app.LatestVersion) || app.LatestVersion == "Latest"
                ? app.Version
                : app.LatestVersion;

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
