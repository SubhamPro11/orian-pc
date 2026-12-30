using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OrionStore.Models;
using Windows.Networking.Connectivity;
using Windows.System.Power;

namespace OrionStore.Services;

public interface IScheduledTaskRunner
{
    Task<(int ExitCode, string Output)> RunSchtasksAsync(string arguments, CancellationToken ct = default);
}

public sealed class SchtasksRunner : IScheduledTaskRunner
{
    public async Task<(int ExitCode, string Output)> RunSchtasksAsync(string arguments, CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (-1, "Failed to start schtasks.exe");
            var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}

public interface IBackgroundTaskService
{
    BackgroundUpdateSettings Settings { get; }
    void SaveSettings(BackgroundUpdateSettings settings);
    Task<bool> ApplyScheduleAsync(CancellationToken ct = default);
    Task<bool> EnsurePathUpToDateOnStartupAsync(CancellationToken ct = default);
    Task<bool> RemoveScheduleAsync(CancellationToken ct = default);
    Task<BackgroundCheckResult> RunBackgroundCheckAsync(
        ICatalogService catalogService,
        IInstalledAppsService installedAppsService,
        IIgnoredUpdatesService ignoredUpdatesService,
        IReleaseService? releaseService = null,
        ICredentialService? credentialService = null,
        HttpClient? httpClient = null,
        Action<int>? notifyAction = null,
        IOrbitService? orbitService = null,
        CancellationToken ct = default);
}

public sealed class BackgroundTaskService : IBackgroundTaskService
{
    public const string TaskName = "OrionStoreBackgroundUpdateCheck";
    public const int MaxReleaseLookupsPerRun = 10;

    private readonly IScheduledTaskRunner _runner;
    private readonly ILogService? _log;
    private readonly string _settingsPath;
    private readonly string _notifiedPath;
    private readonly string _etagPath;
    private readonly string _exePath;

    public BackgroundUpdateSettings Settings { get; private set; }

    public BackgroundTaskService(
        IScheduledTaskRunner? runner = null,
        string? settingsPath = null,
        string? exePath = null,
        ILogService? log = null)
    {
        _runner = runner ?? new SchtasksRunner();
        _log = log;
        var defaultDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore");
        _settingsPath = settingsPath ?? Path.Combine(defaultDir, "background_update_settings.json");
        var dir = Path.GetDirectoryName(_settingsPath) ?? defaultDir;
        _notifiedPath = Path.Combine(dir, "notified_updates.json");
        _etagPath = Path.Combine(dir, "background_etag.txt");
        _exePath = exePath ?? (Environment.ProcessPath ?? "OrionStore.exe");
        Settings = LoadSettings();
    }

    private BackgroundUpdateSettings LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return new BackgroundUpdateSettings();
            return JsonSerializer.Deserialize<BackgroundUpdateSettings>(File.ReadAllText(_settingsPath)) ?? new BackgroundUpdateSettings();
        }
        catch
        {
            return new BackgroundUpdateSettings();
        }
    }

    public void SaveSettings(BackgroundUpdateSettings settings)
    {
        Settings = new BackgroundUpdateSettings
        {
            Enabled = settings.Enabled,
            IntervalHours = settings.IntervalHours is 6 or 12 or 24 ? settings.IntervalHours : 12,
            QuietHoursEnabled = settings.QuietHoursEnabled,
            QuietStartHour = Math.Clamp(settings.QuietStartHour, 0, 23),
            QuietEndHour = Math.Clamp(settings.QuietEndHour, 0, 23),
            LastCheckedUtc = settings.LastCheckedUtc,
            LastError = settings.LastError
        };
        try
        {
            AtomicWriteText(_settingsPath, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Ignore settings write error
        }
    }

    public static string BuildTaskXml(string exePath, int intervalHours, string? userId = null)
    {
        var safeExe = SecurityElement.Escape($"\"{exePath.Trim('"')}\"");
        var safeUser = SecurityElement.Escape(string.IsNullOrWhiteSpace(userId)
            ? $"{Environment.UserDomainName}\\{Environment.UserName}"
            : userId);
        var hours = intervalHours is 6 or 12 or 24 ? intervalHours : 12;
        var startBoundary = DateTimeOffset.Now.AddMinutes(5).ToString("yyyy-MM-dd'T'HH:mm:ss");

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers>
                <TimeTrigger>
                  <Repetition>
                    <Interval>PT{hours}H</Interval>
                    <StopAtDurationEnd>false</StopAtDurationEnd>
                  </Repetition>
                  <StartBoundary>{startBoundary}</StartBoundary>
                  <Enabled>true</Enabled>
                </TimeTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{safeUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>true</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>true</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>true</RunOnlyIfNetworkAvailable>
                <ExecutionTimeLimit>PT5M</ExecutionTimeLimit>
                <Hidden>true</Hidden>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{safeExe}</Command>
                  <Arguments>--background-check</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    public async Task<bool> ApplyScheduleAsync(CancellationToken ct = default)
    {
        if (!Settings.Enabled)
        {
            return await RemoveScheduleAsync(ct);
        }

        var xml = BuildTaskXml(_exePath, Settings.IntervalHours);
        var tempXml = Path.Combine(Path.GetTempPath(), $"orion_task_{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(tempXml, xml, Encoding.Unicode, ct);
            var (exit, output) = await _runner.RunSchtasksAsync($"/Create /F /TN \"{TaskName}\" /XML \"{tempXml}\"", ct);
            if (exit != 0)
            {
                _log?.LogError($"Failed to register scheduled task: {output}");
            }
            return exit == 0;
        }
        finally
        {
            try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
        }
    }

    public async Task<bool> EnsurePathUpToDateOnStartupAsync(CancellationToken ct = default)
    {
        if (!Settings.Enabled) return false;

        var (exit, xmlOutput) = await _runner.RunSchtasksAsync($"/Query /TN \"{TaskName}\" /XML", ct);
        if (exit != 0 || string.IsNullOrWhiteSpace(xmlOutput))
        {
            return await ApplyScheduleAsync(ct);
        }

        var match = Regex.Match(xmlOutput, @"<Command>(.*?)</Command>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var currentCmd = match.Success ? SecurityElement.FromString($"<x>{match.Groups[1].Value}</x>")?.Text?.Trim().Trim('"') : null;
        if (!string.Equals(currentCmd, _exePath.Trim('"'), StringComparison.OrdinalIgnoreCase))
        {
            _log?.LogInfo($"Updating scheduled task path from '{currentCmd}' to '{_exePath}'.");
            return await ApplyScheduleAsync(ct);
        }

        return false;
    }

    public async Task<bool> RemoveScheduleAsync(CancellationToken ct = default)
    {
        var (exit, _) = await _runner.RunSchtasksAsync($"/Delete /TN \"{TaskName}\" /F", ct);
        return exit == 0;
    }

    public static (bool Skip, string? Reason) ShouldSkipCheck(
        BackgroundUpdateSettings settings,
        DateTimeOffset nowLocal,
        bool hasNetwork,
        bool isMetered,
        bool isBatterySaver)
    {
        if (!settings.Enabled) return (true, "Background update checks are disabled.");
        if (!hasNetwork) return (true, "No internet connection.");
        if (isMetered) return (true, "Metered connection detected.");
        if (isBatterySaver) return (true, "Battery saver is active.");

        if (settings.QuietHoursEnabled)
        {
            var h = nowLocal.Hour;
            bool inQuiet = settings.QuietStartHour <= settings.QuietEndHour
                ? h >= settings.QuietStartHour && h < settings.QuietEndHour
                : h >= settings.QuietStartHour || h < settings.QuietEndHour;
            if (inQuiet) return (true, "Quiet hours active.");
        }

        return (false, null);
    }

    public async Task<BackgroundCheckResult> RunBackgroundCheckAsync(
        ICatalogService catalogService,
        IInstalledAppsService installedAppsService,
        IIgnoredUpdatesService ignoredUpdatesService,
        IReleaseService? releaseService = null,
        ICredentialService? credentialService = null,
        HttpClient? httpClient = null,
        Action<int>? notifyAction = null,
        IOrbitService? orbitService = null,
        CancellationToken ct = default)
    {
        var (hasNet, isMetered, isBatterySaver) = ProbeSystemConditions();
        var (skip, reason) = ShouldSkipCheck(Settings, DateTimeOffset.Now, hasNet, isMetered, isBatterySaver);
        if (skip)
        {
            _log?.LogInfo($"Background check skipped: {reason}");
            return new BackgroundCheckResult { Checked = false, SkippedReason = reason };
        }

        try
        {
            // Conditional ETag check on upstream config.json before doing full catalog/release work
            if (httpClient != null && await IsUpstreamUnchangedAsync(httpClient, credentialService, ct))
            {
                Settings.LastCheckedUtc = DateTimeOffset.UtcNow;
                Settings.LastError = null;
                SaveSettings(Settings);
                _log?.LogInfo("Background check: catalog unchanged (304 Not Modified).");
                return new BackgroundCheckResult { Checked = true, UpdatesFound = 0, Notified = false };
            }

            var catalog = await catalogService.LoadCatalogAsync(ct);
            if (catalog.Apps.Count == 0 || catalog.IsFromCache)
            {
                return RecordCheckError("Live catalog unavailable.");
            }

            var installed = await installedAppsService.GetInstalledAppsAsync(ct);

            int remainingLookups = MaxReleaseLookupsPerRun;
            if (releaseService != null)
            {
                var matched = installedAppsService.FindCatalogMatches(catalog.Apps, installed)
                    .Select(m => m.CatalogApp)
                    .Distinct()
                    .Where(a => string.IsNullOrWhiteSpace(a.LatestVersion) ||
                                a.LatestVersion.Equals("Latest", StringComparison.OrdinalIgnoreCase))
                    .Take(remainingLookups)
                    .ToList();

                foreach (var app in matched)
                {
                    if (ct.IsCancellationRequested || remainingLookups <= 0) break;
                    remainingLookups--;
                    var res = await releaseService.FetchReleasesAsync(app, ct);
                    if (res.IsRateLimited)
                    {
                        _log?.LogInfo("Background check stopped early due to provider rate limit (403/429).");
                        remainingLookups = 0;
                        break;
                    }
                    var latest = res.Versions.FirstOrDefault();
                    if (latest != null && !string.IsNullOrWhiteSpace(latest.Version))
                    {
                        app.LatestVersion = latest.Version;
                        app.Version = latest.Version;
                    }
                }
            }

            var allUpdates = installedAppsService.FindAvailableUpdates(catalog.Apps, installed);

            if (orbitService != null)
            {
                var nowUtc = DateTimeOffset.UtcNow;
                foreach (var src in orbitService.GetSources())
                {
                    if (ct.IsCancellationRequested) break;

                    var interval = TimeSpan.FromHours(Math.Clamp(src.CheckIntervalHours, 1, 168));
                    var due = src.LastCheckedUtc == null || (nowUtc - src.LastCheckedUtc.Value) >= interval;
                    if (due && remainingLookups > 0)
                    {
                        remainingLookups--;
                        await orbitService.CheckSourceAsync(src.Id, ct);
                        if (src.StatusMessage.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
                        {
                            _log?.LogInfo("Background check stopped Orbit lookups due to rate limit.");
                            remainingLookups = 0;
                        }
                    }

                    if (OrbitService.IsOrbitUpdateAvailable(src))
                    {
                        allUpdates.Add(new UpdateItem
                        {
                            CatalogApp = src.ToAppItem(),
                            InstalledApp = new InstalledAppInfo
                            {
                                Id = src.Id,
                                DisplayName = src.Name,
                                DisplayVersion = src.DisplayInstalledVersion,
                                Source = "Orbit"
                            },
                            AvailableVersion = src.LatestVersion!
                        });
                    }
                }
            }

            var updates = ignoredUpdatesService.FilterUpdates(allUpdates);

            var notifiedMap = LoadNotifiedVersions();
            var newlyNotifiable = updates.Where(u =>
                !notifiedMap.TryGetValue(u.CatalogApp.Id, out var prevVer) ||
                VersionService.IsNewer(u.AvailableVersion, prevVer)).ToList();

            bool notified = false;
            if (newlyNotifiable.Count > 0 && notifyAction != null)
            {
                notifyAction(newlyNotifiable.Count);
                notified = true;
                foreach (var u in newlyNotifiable)
                {
                    notifiedMap[u.CatalogApp.Id] = u.AvailableVersion;
                }
                SaveNotifiedVersions(notifiedMap);
            }

            Settings.LastCheckedUtc = DateTimeOffset.UtcNow;
            Settings.LastError = null;
            SaveSettings(Settings);
            _log?.LogInfo($"Background check complete: {updates.Count} update(s), {newlyNotifiable.Count} newly notified.");

            return new BackgroundCheckResult
            {
                Checked = true,
                UpdatesFound = updates.Count,
                Notified = notified
            };
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or (HttpStatusCode)429)
        {
            return RecordCheckError("Stopped due to GitHub rate limit (403/429).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogError("Background check error", ex);
            return RecordCheckError(ex.Message);
        }
    }

    private BackgroundCheckResult RecordCheckError(string message)
    {
        Settings.LastCheckedUtc = DateTimeOffset.UtcNow;
        Settings.LastError = FileLogService.RedactSecrets(message);
        SaveSettings(Settings);
        return new BackgroundCheckResult { Checked = false, SkippedReason = Settings.LastError };
    }

    private async Task<bool> IsUpstreamUnchangedAsync(HttpClient http, ICredentialService? creds, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, "https://cdn.jsdelivr.net/gh/RookieEnough/Orion-Data@main/config.json");
            var token = creds?.GetGitHubToken();
            if (!string.IsNullOrWhiteSpace(token))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            if (File.Exists(_etagPath))
            {
                var savedEtag = (await File.ReadAllTextAsync(_etagPath, ct)).Trim();
                if (EntityTagHeaderValue.TryParse(savedEtag, out var etag))
                    req.Headers.IfNoneMatch.Add(etag);
            }

            using var resp = await http.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.NotModified) return true;
            if (resp.Headers.ETag != null)
            {
                AtomicWriteText(_etagPath, resp.Headers.ETag.Tag);
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private Dictionary<string, string> LoadNotifiedVersions()
    {
        try
        {
            if (!File.Exists(_notifiedPath)) return new(StringComparer.OrdinalIgnoreCase);
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_notifiedPath));
            return map != null
                ? new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveNotifiedVersions(Dictionary<string, string> map)
    {
        try
        {
            AtomicWriteText(_notifiedPath, JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Ignore write errors
        }
    }

    public static void AtomicWriteText(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir ?? Path.GetTempPath(), $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    private static (bool HasNetwork, bool IsMetered, bool IsBatterySaver) ProbeSystemConditions()
    {
        bool hasNet = NetworkInterface.GetIsNetworkAvailable();
        bool isMetered = false;
        bool isBatterySaver = false;

        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile != null)
            {
                hasNet = profile.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess;
                var cost = profile.GetConnectionCost();
                isMetered = cost.NetworkCostType is NetworkCostType.Fixed or NetworkCostType.Variable || cost.OverDataLimit;
            }
        }
        catch
        {
            // Ignore WinRT network query failures
        }

        try
        {
            isBatterySaver = PowerManager.EnergySaverStatus == EnergySaverStatus.On;
        }
        catch
        {
            // Ignore WinRT power query failures
        }

        return (hasNet, isMetered, isBatterySaver);
    }
}
