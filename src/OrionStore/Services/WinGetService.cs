using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Management.Deployment;
using OrionStore.Models;

namespace OrionStore.Services;

public interface IWinGetService
{
    Task<WinGetAvailability> CheckAvailabilityAsync(CancellationToken ct = default);
    Task<List<WinGetPackageInfo>> SearchAsync(string query, CancellationToken ct = default);
    Task<List<WinGetPackageInfo>> GetInstalledAndUpdatesAsync(CancellationToken ct = default);
    Task<List<WinGetAgreement>> GetAgreementsAsync(string packageId, CancellationToken ct = default);
    Task<WinGetOperationResult> InstallAsync(string packageId, bool agreementsAccepted, IProgress<double>? progress = null, CancellationToken ct = default);
    Task<WinGetOperationResult> UpgradeAsync(string packageId, bool agreementsAccepted, IProgress<double>? progress = null, CancellationToken ct = default);
    Task<WinGetOperationResult> UninstallAsync(string packageId, IProgress<double>? progress = null, CancellationToken ct = default);
}

public sealed class WinGetService : IWinGetService
{
    private readonly ILogService? _log;
    private string? _lastComFailureEvidence;

    public WinGetService(ILogService? log = null)
    {
        _log = log;
    }

    public async Task<WinGetAvailability> CheckAvailabilityAsync(CancellationToken ct = default)
    {
        try
        {
            var catalog = await ConnectRemoteCatalogAsync(ct);
            if (catalog != null)
            {
                return new WinGetAvailability
                {
                    Available = true,
                    UsingCom = true
                };
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordComFailure("CheckAvailability", ex);
        }

        // Fallback check via winget CLI
        var (exitCode, stdout, _) = await RunWingetCliAsync("--version", ct);
        if (exitCode == 0 && WinGetHelpers.IsWingetVersionSupported(stdout, out _))
        {
            return new WinGetAvailability
            {
                Available = true,
                UsingCom = false,
                DiagnosticMessage = _lastComFailureEvidence
            };
        }

        return new WinGetAvailability
        {
            Available = false,
            UsingCom = false,
            IsMissingOrOutdated = true,
            DiagnosticMessage = _lastComFailureEvidence ??
                "WinGet (App Installer) is missing or outdated. Install or update App Installer from Microsoft Store."
        };
    }

    public async Task<List<WinGetPackageInfo>> SearchAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        try
        {
            var catalog = await ConnectRemoteCatalogAsync(ct);
            if (catalog != null)
            {
                var opts = new FindPackagesOptions { ResultLimit = 25 };
                opts.Filters.Add(new PackageMatchFilter
                {
                    Field = PackageMatchField.Name,
                    Option = PackageFieldMatchOption.ContainsCaseInsensitive,
                    Value = query.Trim()
                });

                var res = await catalog.FindPackagesAsync(opts).AsTask(ct);
                var list = new List<WinGetPackageInfo>();
                for (int i = 0; i < res.Matches.Count; i++)
                {
                    var pkg = res.Matches[i].CatalogPackage;
                    list.Add(ToPackageInfo(pkg));
                }
                return list;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordComFailure("SearchAsync", ex);
        }

        // CLI fallback
        var (exit, stdout, _) = await RunWingetCliAsync(
            $"search --source winget --accept-source-agreements \"{EscapeArg(query.Trim())}\"", ct);
        return exit == 0 ? WinGetHelpers.ParseCliTable(stdout) : [];
    }

    public async Task<List<WinGetPackageInfo>> GetInstalledAndUpdatesAsync(CancellationToken ct = default)
    {
        try
        {
            return await Task.Run(async () =>
            {
                var pm = new PackageManager();
                var remoteRef = pm.GetPackageCatalogByName("winget");
                var localRef = pm.GetLocalPackageCatalog(LocalPackageCatalog.InstalledPackages);
                if (remoteRef != null && localRef != null)
                {
                    var compOpts = new CreateCompositePackageCatalogOptions();
                    compOpts.Catalogs.Add(remoteRef);
                    compOpts.CompositeSearchBehavior = CompositeSearchBehavior.LocalCatalogs;
                    compOpts.InstalledScope = PackageInstallScope.Any;
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
                    var compRef = pm.CreateCompositePackageCatalog(compOpts);
                    var connect = await compRef.ConnectAsync().AsTask(timeoutCts.Token);
                    if (connect.Status == ConnectResultStatus.Ok)
                    {
                        var findRes = await connect.PackageCatalog.FindPackagesAsync(new FindPackagesOptions()).AsTask(timeoutCts.Token);
                        var list = new List<WinGetPackageInfo>();
                        for (int i = 0; i < findRes.Matches.Count; i++)
                        {
                            var pkg = findRes.Matches[i].CatalogPackage;
                            if (pkg.InstalledVersion == null) continue;
                            list.Add(ToPackageInfo(pkg));
                        }
                        return list;
                    }
                }
                return new List<WinGetPackageInfo>();
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordComFailure("GetInstalledAndUpdatesAsync", ex);
        }

        var (exit, stdout, _) = await RunWingetCliAsync("upgrade --accept-source-agreements", ct);
        return exit == 0 ? WinGetHelpers.ParseCliTable(stdout, isUpgradeTable: true) : [];
    }

    public async Task<List<WinGetAgreement>> GetAgreementsAsync(string packageId, CancellationToken ct = default)
    {
        var agreements = new List<WinGetAgreement>();
        try
        {
            var pm = new PackageManager();
            var catRef = pm.GetPackageCatalogByName("winget");
            if (catRef != null)
            {
                var connect = await catRef.ConnectAsync().AsTask(ct);
                if (connect.Status == ConnectResultStatus.Ok)
                {
                    var pkg = await FindExactPackageAsync(connect.PackageCatalog, packageId, ct);
                    var ver = pkg?.DefaultInstallVersion;
                    var meta = ver?.GetCatalogPackageMetadata();
                    if (meta != null)
                    {
                        if (!string.IsNullOrWhiteSpace(meta.License))
                            agreements.Add(new WinGetAgreement("Package License", meta.License, meta.LicenseUrl));
                        if (meta.Agreements != null)
                        {
                            for (int i = 0; i < meta.Agreements.Count; i++)
                            {
                                var a = meta.Agreements[i];
                                agreements.Add(new WinGetAgreement(a.Label ?? "Package Agreement", a.Text ?? string.Empty, a.Url));
                            }
                        }
                    }

                    agreements.Add(new WinGetAgreement(
                        "Source Agreement (winget)",
                        "Microsoft Community Repository terms apply when installing packages from winget.",
                        "https://aka.ms/winget-source-agreements"));
                    return agreements;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordComFailure("GetAgreementsAsync", ex);
        }

        var (exit, stdout, _) = await RunWingetCliAsync(
            $"show --id \"{EscapeArg(packageId)}\" --exact --source winget --accept-source-agreements", ct);
        if (exit == 0)
            agreements.AddRange(WinGetHelpers.ParseCliShowAgreements(stdout));

        if (agreements.Count == 0)
        {
            agreements.Add(new WinGetAgreement(
                "Source & Package Agreements",
                $"Installing '{packageId}' from WinGet requires accepting the source and package license agreements."));
        }
        return agreements;
    }

    public async Task<WinGetOperationResult> InstallAsync(
        string packageId,
        bool agreementsAccepted,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (!agreementsAccepted)
        {
            return new WinGetOperationResult
            {
                Success = false,
                ErrorMessage = "Package and source agreements must be accepted before installing."
            };
        }

        try
        {
            var pm = new PackageManager();
            var catalog = await ConnectRemoteCatalogAsync(ct, pm);
            if (catalog != null)
            {
                var pkg = await FindExactPackageAsync(catalog, packageId, ct);
                if (pkg == null)
                {
                    return new WinGetOperationResult { Success = false, ErrorMessage = $"WinGet package '{packageId}' was not found." };
                }

                var opts = new InstallOptions
                {
                    PackageInstallMode = PackageInstallMode.Interactive,
                    AcceptPackageAgreements = true
                };

                var op = pm.InstallPackageAsync(pkg, opts);
                op.Progress = (_, p) => progress?.Report(Math.Clamp(p.DownloadProgress * 70 + p.InstallationProgress * 30, 0, 100));
                using var reg = ct.Register(() => op.Cancel());
                var res = await op.AsTask(ct);

                return MapComInstallResult(res.Status, res.RebootRequired, res.ExtendedErrorCode);
            }
        }
        catch (OperationCanceledException)
        {
            return new WinGetOperationResult { Cancelled = true, ErrorMessage = "Cancelled by user." };
        }
        catch (Exception ex)
        {
            RecordComFailure("InstallAsync", ex);
        }

        var (exit, _, stderr) = await RunWingetCliAsync(
            $"install --id \"{EscapeArg(packageId)}\" --exact --source winget --accept-source-agreements --accept-package-agreements",
            ct);
        return WinGetHelpers.MapCliExitCode(exit, stderr, usedCliFallback: true, fallbackReason: _lastComFailureEvidence);
    }

    public async Task<WinGetOperationResult> UpgradeAsync(
        string packageId,
        bool agreementsAccepted,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (!agreementsAccepted)
        {
            return new WinGetOperationResult
            {
                Success = false,
                ErrorMessage = "Package and source agreements must be accepted before updating."
            };
        }

        try
        {
            var pm = new PackageManager();
            var localRef = pm.GetLocalPackageCatalog(LocalPackageCatalog.InstalledPackages);
            var remoteRef = pm.GetPackageCatalogByName("winget");
            if (localRef != null && remoteRef != null)
            {
                var compOpts = new CreateCompositePackageCatalogOptions();
                compOpts.Catalogs.Add(remoteRef);
                compOpts.InstalledScope = PackageInstallScope.Any;
                var connect = await pm.CreateCompositePackageCatalog(compOpts).ConnectAsync().AsTask(ct);
                if (connect.Status == ConnectResultStatus.Ok)
                {
                    var pkg = await FindExactPackageAsync(connect.PackageCatalog, packageId, ct);
                    if (pkg != null)
                    {
                        var opts = new InstallOptions
                        {
                            PackageInstallMode = PackageInstallMode.Interactive,
                            AcceptPackageAgreements = true
                        };
                        var op = pm.UpgradePackageAsync(pkg, opts);
                        op.Progress = (_, p) => progress?.Report(Math.Clamp(p.DownloadProgress * 70 + p.InstallationProgress * 30, 0, 100));
                        using var reg = ct.Register(() => op.Cancel());
                        var res = await op.AsTask(ct);
                        return MapComInstallResult(res.Status, res.RebootRequired, res.ExtendedErrorCode);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return new WinGetOperationResult { Cancelled = true, ErrorMessage = "Cancelled by user." };
        }
        catch (Exception ex)
        {
            RecordComFailure("UpgradeAsync", ex);
        }

        var (exit, _, stderr) = await RunWingetCliAsync(
            $"upgrade --id \"{EscapeArg(packageId)}\" --exact --accept-source-agreements --accept-package-agreements",
            ct);
        return WinGetHelpers.MapCliExitCode(exit, stderr, usedCliFallback: true, fallbackReason: _lastComFailureEvidence);
    }

    public async Task<WinGetOperationResult> UninstallAsync(
        string packageId,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            var pm = new PackageManager();
            var localRef = pm.GetLocalPackageCatalog(LocalPackageCatalog.InstalledPackages);
            if (localRef != null)
            {
                var connect = await localRef.ConnectAsync().AsTask(ct);
                if (connect.Status == ConnectResultStatus.Ok)
                {
                    var pkg = await FindExactPackageAsync(connect.PackageCatalog, packageId, ct);
                    if (pkg != null)
                    {
                        var op = pm.UninstallPackageAsync(pkg, new UninstallOptions
                        {
                            PackageUninstallMode = PackageUninstallMode.Interactive
                        });
                        op.Progress = (_, p) => progress?.Report(Math.Clamp(p.UninstallationProgress * 100, 0, 100));
                        using var reg = ct.Register(() => op.Cancel());
                        var res = await op.AsTask(ct);
                        var reboot = res.RebootRequired;
                        return res.Status == UninstallResultStatus.Ok
                            ? new WinGetOperationResult { Success = true, RebootRequired = reboot }
                            : new WinGetOperationResult
                            {
                                Success = false,
                                RebootRequired = reboot,
                                ExitCode = res.ExtendedErrorCode?.HResult ?? -1,
                                ErrorMessage = $"WinGet uninstall failed ({res.Status}): {res.ExtendedErrorCode?.Message}"
                            };
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return new WinGetOperationResult { Cancelled = true, ErrorMessage = "Cancelled by user." };
        }
        catch (Exception ex)
        {
            RecordComFailure("UninstallAsync", ex);
        }

        var (exit, _, stderr) = await RunWingetCliAsync(
            $"uninstall --id \"{EscapeArg(packageId)}\" --exact --accept-source-agreements",
            ct);
        return WinGetHelpers.MapCliExitCode(exit, stderr, usedCliFallback: true, fallbackReason: _lastComFailureEvidence);
    }

    private async Task<PackageCatalog?> ConnectRemoteCatalogAsync(CancellationToken ct, PackageManager? existingPm = null)
    {
        var pm = existingPm ?? new PackageManager();
        var catRef = pm.GetPackageCatalogByName("winget");
        if (catRef == null) return null;
        var res = await catRef.ConnectAsync().AsTask(ct);
        return res.Status == ConnectResultStatus.Ok ? res.PackageCatalog : null;
    }

    private static async Task<CatalogPackage?> FindExactPackageAsync(PackageCatalog catalog, string packageId, CancellationToken ct)
    {
        var opts = new FindPackagesOptions { ResultLimit = 1 };
        opts.Filters.Add(new PackageMatchFilter
        {
            Field = PackageMatchField.Id,
            Option = PackageFieldMatchOption.EqualsCaseInsensitive,
            Value = packageId
        });
        var res = await catalog.FindPackagesAsync(opts).AsTask(ct);
        return res.Matches.Count > 0 ? res.Matches[0].CatalogPackage : null;
    }

    private static WinGetPackageInfo ToPackageInfo(CatalogPackage pkg)
    {
        var ver = pkg.DefaultInstallVersion;
        string? publisher = null;
        string? license = null;
        string? licenseUrl = null;
        string? iconUrl = null;

        try
        {
            var meta = ver?.GetCatalogPackageMetadata();
            if (meta != null)
            {
                publisher = meta.Publisher;
                license = meta.License;
                licenseUrl = meta.LicenseUrl;
                if (meta.Icons != null && meta.Icons.Count > 0)
                {
                    iconUrl = meta.Icons[0]?.Url;
                }
            }
        }
        catch
        {
            // Metadata fetch is optional
        }

        string? availVer = null;
        try
        {
            if (pkg.IsUpdateAvailable && pkg.AvailableVersions.Count > 0)
                availVer = pkg.AvailableVersions[0].Version;
        }
        catch
        {
            // Ignore
        }

        return new WinGetPackageInfo
        {
            Id = pkg.Id,
            Name = pkg.Name,
            Publisher = publisher ?? "WinGet",
            Version = availVer ?? ver?.Version ?? pkg.InstalledVersion?.Version ?? "Latest",
            InstalledVersion = pkg.InstalledVersion?.Version,
            AvailableVersion = availVer,
            IconUrl = iconUrl,
            License = license,
            LicenseUrl = licenseUrl
        };
    }

    private static WinGetOperationResult MapComInstallResult(InstallResultStatus status, bool rebootRequired, Exception? extendedError)
    {
        if (status == InstallResultStatus.Ok)
            return new WinGetOperationResult { Success = true, RebootRequired = rebootRequired };

        return new WinGetOperationResult
        {
            Success = false,
            RebootRequired = rebootRequired,
            ExitCode = extendedError?.HResult ?? -1,
            ErrorMessage = extendedError != null
                ? $"WinGet install failed ({status}): {extendedError.Message}"
                : $"WinGet install failed with status {status}."
        };
    }

    private void RecordComFailure(string operation, Exception ex)
    {
        var evidence = $"WinGet COM '{operation}' failed with {ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}";
        _lastComFailureEvidence = evidence;
        _log?.LogError(evidence, ex);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunWingetCliAsync(string arguments, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo("winget.exe", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return (-1, string.Empty, "Could not start winget.exe.");

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (OperationCanceledException)
        {
            return (-1, string.Empty, "Cancelled.");
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
    }

    private static string EscapeArg(string s) => s.Replace("\"", "\\\"");
}
