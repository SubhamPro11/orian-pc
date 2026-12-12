using System.Diagnostics;
using System.Text.Json;
using OrionStore.Models;
using Windows.Management.Deployment;

namespace OrionStore.Services;

public interface IInstallerService
{
    Task<bool> InstallAsync(
        DownloadItem item,
        string installRootDir,
        Func<string, string, Task<bool>> confirmActionAsync,
        CancellationToken ct = default);
}

public sealed class InstallerService : IInstallerService
{
    private readonly string _portableDbPath;

    public InstallerService(string? portableDbPath = null)
    {
        _portableDbPath = portableDbPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "installed_portable.json");
    }

    public async Task<bool> InstallAsync(
        DownloadItem item,
        string installRootDir,
        Func<string, string, Task<bool>> confirmActionAsync,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(item.LocalFilePath) || !File.Exists(item.LocalFilePath))
            throw new FileNotFoundException("Downloaded installer file was not found.", item.LocalFilePath);

        if (confirmActionAsync == null)
            throw new InvalidOperationException("User confirmation callback is required before running any installer.");

        var actionDesc = item.PackageType == PackageType.Zip
            ? $"Extract portable archive '{item.FileName}' for {item.AppName} ({item.Version})?"
            : $"Run {item.PackageType} installer '{item.FileName}' for {item.AppName} ({item.Version})?";

        var confirmed = await confirmActionAsync($"Install {item.AppName}", actionDesc);
        if (!confirmed) return false;

        item.Status = DownloadStatus.Installing;
        item.StatusDetail = "Installing...";

        try
        {
            switch (item.PackageType)
            {
                case PackageType.Zip:
                {
                    var safeId = PathSecurity.SanitizeFileName(item.AppId);
                    var targetDir = PathSecurity.ResolveConfinedPath(installRootDir, safeId);
                    PathSecurity.SafeExtractZip(item.LocalFilePath, targetDir);
                    await RecordPortableInstallAsync(item, targetDir, ct);
                    break;
                }
                case PackageType.Msi:
                {
                    var psi = new ProcessStartInfo("msiexec.exe", $"/i \"{item.LocalFilePath}\"")
                    {
                        UseShellExecute = true
                    };
                    Process.Start(psi);
                    break;
                }
                case PackageType.Msix:
                {
                    var pm = new PackageManager();
                    var uri = new Uri(Path.GetFullPath(item.LocalFilePath));
                    await pm.AddPackageAsync(uri, null, DeploymentOptions.None);
                    break;
                }
                case PackageType.Exe:
                {
                    var psi = new ProcessStartInfo(item.LocalFilePath)
                    {
                        UseShellExecute = true
                    };
                    Process.Start(psi);
                    break;
                }
                default:
                    throw new NotSupportedException($"Unsupported package type: {item.PackageType}");
            }

            item.Status = DownloadStatus.Completed;
            item.StatusDetail = "Installed";
            return true;
        }
        catch (Exception ex)
        {
            item.Status = DownloadStatus.Failed;
            item.ErrorMessage = ex.Message;
            item.StatusDetail = $"Install failed: {ex.Message}";
            return false;
        }
    }

    private async Task RecordPortableInstallAsync(DownloadItem item, string installDir, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(_portableDbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var list = new List<InstalledAppInfo>();
        if (File.Exists(_portableDbPath))
        {
            try
            {
                var existing = await File.ReadAllTextAsync(_portableDbPath, ct);
                list = JsonSerializer.Deserialize<List<InstalledAppInfo>>(existing) ?? [];
            }
            catch
            {
                list = [];
            }
        }

        list.RemoveAll(x => string.Equals(x.Id, item.AppId, StringComparison.OrdinalIgnoreCase));
        list.Add(new InstalledAppInfo
        {
            Id = item.AppId,
            DisplayName = item.AppName,
            DisplayVersion = item.Version,
            Source = "Portable",
            InstallLocation = installDir
        });

        var json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(_portableDbPath, json, ct);
    }
}
