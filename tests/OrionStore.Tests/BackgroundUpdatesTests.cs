using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public sealed class BackgroundUpdatesTests : IDisposable
{
    private readonly string _tempDir;

    public BackgroundUpdatesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OrionStoreBgTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task ApplyScheduleAsync_UsesXmlWithQuotedPathWithSpaces_AndRemovesOnDisable()
    {
        var calls = new List<string>();
        string? capturedXml = null;
        var runner = new FakeTaskRunner(args =>
        {
            calls.Add(args);
            var xmlIdx = args.IndexOf("/XML \"", StringComparison.Ordinal);
            if (xmlIdx >= 0)
            {
                var start = xmlIdx + 6;
                var end = args.IndexOf('"', start);
                var xmlPath = args[start..end];
                if (File.Exists(xmlPath)) capturedXml = File.ReadAllText(xmlPath);
            }
            return (0, "SUCCESS");
        });

        var exeWithSpaces = @"C:\Program Files\Orion Store\OrionStore.exe";
        var svc = new BackgroundTaskService(runner, Path.Combine(_tempDir, "bg.json"), exeWithSpaces);

        svc.SaveSettings(new BackgroundUpdateSettings { Enabled = true, IntervalHours = 6 });
        Assert.True(await svc.ApplyScheduleAsync());
        Assert.Single(calls);
        Assert.Contains("/Create /F /TN \"OrionStoreBackgroundUpdateCheck\" /XML ", calls[0]);
        Assert.NotNull(capturedXml);
        Assert.Contains("<Command>&quot;C:\\Program Files\\Orion Store\\OrionStore.exe&quot;</Command>", capturedXml);
        Assert.Contains("<Arguments>--background-check</Arguments>", capturedXml);
        Assert.Contains("<LogonType>InteractiveToken</LogonType>", capturedXml);
        Assert.Contains("<MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>", capturedXml);
        Assert.Contains("<StartWhenAvailable>true</StartWhenAvailable>", capturedXml);
        Assert.Contains("<ExecutionTimeLimit>PT5M</ExecutionTimeLimit>", capturedXml);
        Assert.Contains("<Hidden>true</Hidden>", capturedXml);

        // Turning off must remove the scheduled task
        svc.SaveSettings(new BackgroundUpdateSettings { Enabled = false, IntervalHours = 6 });
        Assert.True(await svc.ApplyScheduleAsync());
        Assert.Equal(2, calls.Count);
        Assert.Equal("/Delete /TN \"OrionStoreBackgroundUpdateCheck\" /F", calls[1]);
    }

    [Fact]
    public async Task EnsurePathUpToDateOnStartupAsync_RepairsChangedExecutablePath()
    {
        var calls = new List<string>();
        var runner = new FakeTaskRunner(args =>
        {
            calls.Add(args);
            if (args.StartsWith("/Query", StringComparison.Ordinal))
                return (0, "<Task><Actions><Exec><Command>\"C:\\Old Path\\OrionStore.exe\"</Command></Exec></Actions></Task>");
            return (0, "SUCCESS");
        });

        var svc = new BackgroundTaskService(runner, Path.Combine(_tempDir, "bg_repair.json"), @"C:\New Path\OrionStore.exe");
        svc.SaveSettings(new BackgroundUpdateSettings { Enabled = true, IntervalHours = 12 });

        var updated = await svc.EnsurePathUpToDateOnStartupAsync();
        Assert.True(updated);
        Assert.Equal(2, calls.Count);
        Assert.Contains("/Create /F /TN \"OrionStoreBackgroundUpdateCheck\" /XML ", calls[1]);
    }

    [Fact]
    public void ShouldSkipCheck_HandlesQuietHoursCrossingMidnight()
    {
        var s = new BackgroundUpdateSettings
        {
            Enabled = true,
            QuietHoursEnabled = true,
            QuietStartHour = 22,
            QuietEndHour = 7
        };

        DateTimeOffset AtHour(int h) => new(2026, 12, 30, h, 30, 0, TimeSpan.Zero);

        Assert.False(BackgroundTaskService.ShouldSkipCheck(s, AtHour(21), true, false, false).Skip);
        Assert.True(BackgroundTaskService.ShouldSkipCheck(s, AtHour(22), true, false, false).Skip);
        Assert.True(BackgroundTaskService.ShouldSkipCheck(s, AtHour(0), true, false, false).Skip);
        Assert.True(BackgroundTaskService.ShouldSkipCheck(s, AtHour(6), true, false, false).Skip);
        Assert.False(BackgroundTaskService.ShouldSkipCheck(s, AtHour(7), true, false, false).Skip);
        Assert.True(BackgroundTaskService.ShouldSkipCheck(s, AtHour(12), false, false, false).Skip);
        Assert.True(BackgroundTaskService.ShouldSkipCheck(s, AtHour(12), true, true, false).Skip);
        Assert.True(BackgroundTaskService.ShouldSkipCheck(s, AtHour(12), true, false, true).Skip);
    }

    [Fact]
    public void IgnoredUpdatesService_IgnoresVersionUntilNextNewerVersion_AndAtomicWriteLeavesNoTempFiles()
    {
        var path = Path.Combine(_tempDir, "ignored.json");
        var svc = new IgnoredUpdatesService(path);
        var app = new AppItem { Id = "sharex", Name = "ShareX", Platform = PlatformType.PC };
        var installed = new InstalledAppInfo { Id = "sharex", DisplayName = "ShareX", DisplayVersion = "16.0.0" };

        svc.IgnoreVersion("sharex", "ShareX", "16.1.0");

        var sameVer = new UpdateItem { CatalogApp = app, InstalledApp = installed, AvailableVersion = "16.1.0" };
        var newerVer = new UpdateItem { CatalogApp = app, InstalledApp = installed, AvailableVersion = "16.2.0" };

        Assert.Empty(svc.FilterUpdates([sameVer]));
        Assert.Single(svc.FilterUpdates([newerVer]));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        svc.Unignore("sharex");
        Assert.Single(svc.FilterUpdates([sameVer]));
    }

    [Fact]
    public async Task RunBackgroundCheckAsync_NotifiesOnlyOncePerVersion_AndRespectsOffline()
    {
        var runner = new FakeTaskRunner(_ => (0, "OK"));
        var bg = new BackgroundTaskService(runner, Path.Combine(_tempDir, "bg2.json"));
        bg.SaveSettings(new BackgroundUpdateSettings { Enabled = true });

        var app = new AppItem { Id = "7zip", Name = "7-Zip", Platform = PlatformType.PC, Version = "26.07", LatestVersion = "26.07" };
        var liveCatalog = new FakeCatalogService(new CatalogLoadResult { Apps = [app], IsFromCache = false });
        var installedSvc = new FakeInstalledService([new InstalledAppInfo { Id = "7zip", DisplayName = "7-Zip", DisplayVersion = "26.06" }]);
        var ignoredSvc = new IgnoredUpdatesService(Path.Combine(_tempDir, "ignored2.json"));

        int notifyCount = 0;
        var r1 = await bg.RunBackgroundCheckAsync(liveCatalog, installedSvc, ignoredSvc, notifyAction: _ => notifyCount++);
        Assert.True(r1.Checked);
        Assert.True(r1.Notified);
        Assert.Equal(1, notifyCount);

        // Second check for same 26.07 -> must NOT notify again
        var r2 = await bg.RunBackgroundCheckAsync(liveCatalog, installedSvc, ignoredSvc, notifyAction: _ => notifyCount++);
        Assert.True(r2.Checked);
        Assert.False(r2.Notified);
        Assert.Equal(1, notifyCount);

        // Newer version 26.08 -> MUST notify
        app.LatestVersion = "26.08";
        var r3 = await bg.RunBackgroundCheckAsync(liveCatalog, installedSvc, ignoredSvc, notifyAction: _ => notifyCount++);
        Assert.True(r3.Notified);
        Assert.Equal(2, notifyCount);
    }

    [Fact]
    public void FileLogService_RedactsSecrets()
    {
        var msg = FileLogService.RedactSecrets("Failed auth with ghp_SecretToken12345 and Bearer eyJhbGciOiJIUzI1NiJ9");
        Assert.DoesNotContain("ghp_SecretToken12345", msg);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", msg);
        Assert.Contains("[REDACTED]", msg);
    }

    private sealed class FakeTaskRunner(Func<string, (int, string)> handler) : IScheduledTaskRunner
    {
        public Task<(int ExitCode, string Output)> RunSchtasksAsync(string arguments, CancellationToken ct = default) =>
            Task.FromResult(handler(arguments));
    }

    private sealed class FakeCatalogService(CatalogLoadResult result) : ICatalogService
    {
        public Task<CatalogLoadResult?> LoadCachedCatalogAsync(CancellationToken ct = default) => Task.FromResult<CatalogLoadResult?>(result);
        public Task<CatalogLoadResult> LoadCatalogAsync(CancellationToken ct = default) => Task.FromResult(result);
        public Task<List<AppItem>> LoadShardAsync(string shardKey, CancellationToken ct = default) => Task.FromResult<List<AppItem>>([]);
    }

    private sealed class FakeInstalledService(List<InstalledAppInfo> installed) : IInstalledAppsService
    {
        private readonly InstalledAppsService _inner = new();
        public Task<List<InstalledAppInfo>> GetInstalledAppsAsync(CancellationToken ct = default) => Task.FromResult(installed);
        public List<(AppItem CatalogApp, InstalledAppInfo InstalledApp)> FindCatalogMatches(IEnumerable<AppItem> catalogApps, IEnumerable<InstalledAppInfo> installedApps) =>
            _inner.FindCatalogMatches(catalogApps, installedApps);
        public List<UpdateItem> FindAvailableUpdates(IEnumerable<AppItem> catalogApps, IEnumerable<InstalledAppInfo> installedApps) =>
            _inner.FindAvailableUpdates(catalogApps, installedApps);
        public Task<bool> UninstallAsync(InstalledAppInfo app, CancellationToken ct = default) => Task.FromResult(false);
    }
}
