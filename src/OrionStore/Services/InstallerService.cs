using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OrionStore.Models;
using Windows.Management.Deployment;

namespace OrionStore.Services;

public interface IInstallerService
{
    Task<InstallSafetyReport> InspectLocalFileAsync(string filePath, string? appId = null, CancellationToken ct = default);
    Task<bool> InstallAsync(
        DownloadItem item,
        string installRootDir,
        Func<string, string, Task<bool>> confirmActionAsync,
        CancellationToken ct = default);
}

public sealed class InstallerService : IInstallerService
{
    private readonly string _portableDbPath;
    private readonly IAuthenticodeService? _authenticode;
    private readonly IVirusTotalService? _virusTotal;

    public InstallerService(
        string? portableDbPath = null,
        IAuthenticodeService? authenticode = null,
        IVirusTotalService? virusTotal = null)
    {
        _authenticode = authenticode;
        _virusTotal = virusTotal;
        _portableDbPath = portableDbPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "installed_portable.json");
    }

    public async Task<InstallSafetyReport> InspectLocalFileAsync(string filePath, string? appId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("Installer file was not found.", filePath);

        var fi = new FileInfo(filePath);
        var sha256 = await PathSecurity.ComputeSha256Async(filePath, ct);

        var pkgType = CatalogParser.DeterminePackageType(filePath);
        var sig = pkgType is PackageType.Exe or PackageType.Msi or PackageType.Msix
            ? (_authenticode != null
                ? await _authenticode.InspectFileAsync(filePath, appId, ct)
                : new SignatureInfo { Status = SignatureStatus.CouldNotVerify, StatusLabel = "Could not verify" })
            : new SignatureInfo { Status = SignatureStatus.CouldNotVerify, StatusLabel = "Could not verify", ProblemDetail = $"Authenticode PE inspection is not supported for {pkgType}." };

        VirusTotalReport? vt = null;
        if (_virusTotal != null)
        {
            try
            {
                vt = await _virusTotal.LookupHashAsync(sha256, ct);
            }
            catch
            {
                // Never fail an install because VirusTotal is unavailable
            }
        }

        return new InstallSafetyReport
        {
            FileName = fi.Name,
            FileSizeBytes = fi.Length,
            Sha256 = sha256,
            Signature = sig,
            VirusTotal = vt
        };
    }

    public static string FormatSafetyPrompt(
        InstallSafetyReport report,
        PackageType pkgType,
        string appName,
        string? version,
        bool isOrbit = false,
        string? expectedSha256 = null)
    {
        var sb = new StringBuilder();
        var actionLine = pkgType == PackageType.Zip
            ? $"Extract portable archive '{report.FileName}' for {appName} ({version ?? "Local"})?"
            : $"Run {pkgType} installer '{report.FileName}' for {appName} ({version ?? "Local"})?";
        sb.AppendLine(actionLine);
        if (isOrbit)
        {
            sb.AppendLine("Notice: Orbit apps are not reviewed by Orion Store.");
        }
        sb.AppendLine();
        sb.AppendLine($"Size: {report.FileSizeBytes / (1024.0 * 1024.0):F2} MB ({report.FileSizeBytes:N0} bytes)");
        sb.AppendLine($"SHA-256: {report.Sha256}");
        sb.AppendLine(string.IsNullOrWhiteSpace(expectedSha256)
            ? "Published Checksum: No checksum published"
            : $"Published Checksum: {expectedSha256}");
        sb.AppendLine();

        // Authenticode panel
        sb.AppendLine($"Signature: {report.Signature.StatusLabel}");
        if (!string.IsNullOrWhiteSpace(report.Signature.Publisher))
            sb.AppendLine($"Publisher: {report.Signature.Publisher}");
        if (!string.IsNullOrWhiteSpace(report.Signature.ProblemDetail))
            sb.AppendLine($"Warning: {report.Signature.ProblemDetail}");
        if (report.Signature.Status == SignatureStatus.Unsigned && pkgType is PackageType.Exe or PackageType.Msi or PackageType.Msix)
            sb.AppendLine("Warning: This file is unsigned. Unsigned installers are common among independent developers, but verify the source before running.");
        if (report.Signature.SignerChangedFromPrevious)
            sb.AppendLine($"WARNING: Publisher changed from previous version ('{report.Signature.PreviousPublisher}' → '{report.Signature.Publisher}').");

        // VirusTotal panel
        if (report.VirusTotal != null)
        {
            sb.AppendLine();
            sb.AppendLine($"VirusTotal: {report.VirusTotal.Summary}");
            if (!string.IsNullOrWhiteSpace(report.VirusTotal.Sha256) &&
                report.VirusTotal.Status == VirusTotalStatus.Available)
            {
                sb.AppendLine($"Report: {report.VirusTotal.ReportUrl}");
            }
        }

        sb.AppendLine();
        sb.Append("Note: A valid signature or clean VirusTotal scan is evidence, not a guarantee of safety. Interactive mode is always used.");
        return sb.ToString();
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

        var report = await InspectLocalFileAsync(item.LocalFilePath, item.AppId, ct);
        var isOrbit = item.AppId.StartsWith("orbit:", StringComparison.OrdinalIgnoreCase);
        var prompt = FormatSafetyPrompt(report, item.PackageType, item.AppName, item.Version, isOrbit, item.ExpectedSha256);

        var confirmed = await confirmActionAsync($"Install {item.AppName}", prompt);
        if (!confirmed) return false;

        // Prevent TOCTOU file swap between safety inspection and launch
        var preLaunchHash = await PathSecurity.ComputeSha256Async(item.LocalFilePath, ct);
        if (!string.Equals(preLaunchHash, report.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            item.Status = DownloadStatus.Failed;
            item.ErrorMessage = "Installer file changed on disk after safety inspection. Installation aborted.";
            item.StatusDetail = "File modified";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(item.AppId))
            _authenticode?.RecordAcceptedSigner(item.AppId, report.Signature);

        item.Status = DownloadStatus.Installing;
        item.StatusDetail = "Installing...";

        try
        {
            // Ignore any "silent" claims in filenames or metadata: always launch interactively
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
