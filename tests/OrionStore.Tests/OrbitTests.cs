using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public class OrbitTests
{
    [Fact]
    public void TryNormalizeRepoUrl_HandlesSubgroupsReleasesTagTreeAndRejectsInvalid()
    {
        Assert.True(OrbitService.TryNormalizeRepoUrl("https://github.com/zed-industries/zed/releases/tag/v1.0.0", out var p1, out var r1, out var u1, out _));
        Assert.Equal(SourceProvider.GitHub, p1);
        Assert.Equal("zed-industries/zed", r1);
        Assert.Equal("https://github.com/zed-industries/zed", u1);

        Assert.True(OrbitService.TryNormalizeRepoUrl("https://github.com/zed-industries/zed/tree/main/src", out _, out r1, out u1, out _));
        Assert.Equal("zed-industries/zed", r1);

        Assert.True(OrbitService.TryNormalizeRepoUrl("https://gitlab.com/group/sub/deep/my-app/-/releases/tag/v2.0", out var p2, out var r2, out var u2, out _));
        Assert.Equal(SourceProvider.GitLab, p2);
        Assert.Equal("group/sub/deep/my-app", r2);
        Assert.Equal("https://gitlab.com/group/sub/deep/my-app", u2);

        Assert.True(OrbitService.TryNormalizeRepoUrl("https://gitlab.com/group/sub/my-app/tree/main", out _, out r2, out u2, out _));
        Assert.Equal("group/sub/my-app", r2);

        Assert.True(OrbitService.TryNormalizeRepoUrl("https://codeberg.org/owner/repo/releases", out var p3, out var r3, out var u3, out _));
        Assert.Equal(SourceProvider.Codeberg, p3);
        Assert.Equal("owner/repo", r3);
        Assert.Equal("https://codeberg.org/owner/repo", u3);

        Assert.False(OrbitService.TryNormalizeRepoUrl("http://github.com/owner/repo", out _, out _, out _, out _));
        Assert.False(OrbitService.TryNormalizeRepoUrl("https://evil.example.com/owner/repo", out _, out _, out _, out _));
        Assert.False(OrbitService.TryNormalizeRepoUrl("https://github.com/owner/../secret", out _, out _, out _, out _));
        Assert.False(OrbitService.TryNormalizeRepoUrl("https://github.com/onlyowner", out _, out _, out _, out _));
    }

    [Fact]
    public async Task RememberedPattern_AppliesAcrossTwoReleasesWithoutVersion()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orion-orbit-pat-{Guid.NewGuid():N}.json");
        try
        {
            var fakeRel = new FakeReleaseService();
            var svc = new OrbitService(fakeRel, storePath: tempPath);
            var (_, src, _) = svc.AddOrUpdateSource("https://github.com/owner/app");

            // Release 1.0.0: user prefers the portable ZIP instead of MSI
            fakeRel.NextResult = new ReleaseFetchResult
            {
                Versions =
                [
                    new VersionOption
                    {
                        Stream = UpdateStream.Stable,
                        Version = "1.0.0",
                        Variants =
                        [
                            new AppVariant { FileName = "myapp-1.0.0-win-x64.msi", Arch = "x64", PackageType = PackageType.Msi, Url = "https://github.com/owner/app/1.msi" },
                            new AppVariant { FileName = "myapp-1.0.0-win-x64-portable.zip", Arch = "x64", PackageType = PackageType.Zip, Url = "https://github.com/owner/app/1.zip" }
                        ]
                    }
                ]
            };
            await svc.CheckSourceAsync(src!.Id);
            svc.SavePreferredAsset(src.Id, "myapp-1.0.0-win-x64-portable.zip");
            Assert.Equal("myapp-{ver}-win-x64-portable.zip", src.PreferredAssetPattern);

            // Release 2.0.0: automatically picks portable ZIP via pattern
            fakeRel.NextResult = new ReleaseFetchResult
            {
                Versions =
                [
                    new VersionOption
                    {
                        Stream = UpdateStream.Stable,
                        Version = "2.0.0",
                        Variants =
                        [
                            new AppVariant { FileName = "myapp-2.0.0-win-x64.msi", Arch = "x64", PackageType = PackageType.Msi, Url = "https://github.com/owner/app/2.msi" },
                            new AppVariant { FileName = "myapp-2.0.0-win-x64-portable.zip", Arch = "x64", PackageType = PackageType.Zip, Url = "https://github.com/owner/app/2.zip" }
                        ]
                    }
                ]
            };
            var updated = await svc.CheckSourceAsync(src.Id);
            Assert.Equal("myapp-2.0.0-win-x64-portable.zip", updated!.SelectedVariant?.FileName);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    [Fact]
    public void SafetyPrompt_And_DigestParsing_WorkAsRequired()
    {
        var report = new InstallSafetyReport
        {
            FileName = "orbit-app.exe",
            FileSizeBytes = 1024 * 1024,
            Sha256 = new string('a', 64),
            Signature = new SignatureInfo { Status = SignatureStatus.Unsigned, StatusLabel = "Unsigned" }
        };
        var prompt = InstallerService.FormatSafetyPrompt(report, PackageType.Exe, "OrbitApp", "1.0.0", isOrbit: true, expectedSha256: null);
        Assert.Contains("Orbit apps are not reviewed by Orion Store", prompt);
        Assert.Contains("No checksum published", prompt);

        var ghJson = """
        [
          {
            "id": 4242,
            "tag_name": "v1.2.3",
            "name": "v1.2.3",
            "prerelease": false,
            "published_at": "2026-05-01T00:00:00Z",
            "assets": [
              {
                "name": "app-x64.exe",
                "browser_download_url": "https://github.com/o/r/releases/download/v1.2.3/app-x64.exe",
                "size": 12345,
                "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
              }
            ]
          }
        ]
        """;
        var parsed = ReleaseService.ParseGitHubOrCodebergReleases(ghJson);
        var ver = Assert.Single(parsed);
        Assert.Equal(4242, ver.ReleaseId);
        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", ver.Variants[0].Sha256);
    }

    [Fact]
    public void UnknownInstalledVersion_NeverShowsFalseUpdate_AndNonSemverFallsBackToIdOrDate()
    {
        var unknownSrc = new OrbitSource
        {
            Id = "orbit:github:o/r",
            Name = "App",
            InstalledVersion = null,
            LatestVersion = "2.0.0"
        };
        Assert.Equal("unknown", unknownSrc.DisplayInstalledVersion);
        Assert.False(OrbitService.IsOrbitUpdateAvailable(unknownSrc));

        // Confirmed semver update
        unknownSrc.InstalledVersion = "1.0.0";
        Assert.True(OrbitService.IsOrbitUpdateAvailable(unknownSrc));

        // Non-semver fallback to ReleaseId
        var nonSemverId = new OrbitSource
        {
            Id = "orbit:github:o/r2",
            Name = "Rolling",
            InstalledVersion = "rolling-old",
            InstalledReleaseId = 100,
            LatestVersion = "rolling-new",
            LatestReleaseId = 105
        };
        Assert.True(OrbitService.IsOrbitUpdateAvailable(nonSemverId));
        nonSemverId.LatestReleaseId = 100;
        Assert.False(OrbitService.IsOrbitUpdateAvailable(nonSemverId));

        // Non-semver fallback to PublishedAt
        var t1 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var nonSemverDate = new OrbitSource
        {
            Id = "orbit:github:o/r3",
            Name = "Nightly",
            InstalledVersion = "nightly",
            InstalledPublishedAt = t1,
            LatestVersion = "nightly",
            LatestPublishedAt = t1.AddDays(1)
        };
        Assert.True(OrbitService.IsOrbitUpdateAvailable(nonSemverDate));
    }

    [Fact]
    public void FindCatalogDuplicate_MatchesProviderAndRepoPath()
    {
        var catalog = new List<AppItem>
        {
            new() { Id = "cat-zed", Name = "Zed", RepoUrl = "https://github.com/zed-industries/zed" }
        };

        var dup = OrbitService.FindCatalogDuplicate(catalog, SourceProvider.GitHub, "zed-industries/zed");
        Assert.NotNull(dup);
        Assert.Equal("Zed", dup!.Name);

        Assert.Null(OrbitService.FindCatalogDuplicate(catalog, SourceProvider.GitLab, "zed-industries/zed"));
    }

    [Fact]
    public void FileNameFilter_SupportsKeywordAndRegexWithTimeout()
    {
        Assert.True(OrbitService.MatchesFileNameFilter("app-setup-x64.exe", "setup"));
        Assert.False(OrbitService.MatchesFileNameFilter("app-portable.zip", "setup"));

        Assert.True(OrbitService.MatchesFileNameFilter("app-win-x64.msi", @"/win-x64\.msi$/"));
        Assert.False(OrbitService.MatchesFileNameFilter("app-win-arm64.msi", @"/win-x64\.msi$/"));

        // Catastrophic backtracking regex must time out safely within ~100ms instead of hanging
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var matched = OrbitService.MatchesFileNameFilter(new string('a', 32) + "!", @"/(a+)+$/");
        sw.Stop();
        Assert.False(matched);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RenamedRepo_RequiresUserConfirmationBeforeUpdatingStoredUrl()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orion-orbit-ren-{Guid.NewGuid():N}.json");
        try
        {
            var fakeRel = new FakeReleaseService
            {
                NextResult = new ReleaseFetchResult { RedirectedRepoUrl = "https://github.com/new-org/new-repo" }
            };
            var svc = new OrbitService(fakeRel, storePath: tempPath);
            var (_, src, _) = svc.AddOrUpdateSource("https://github.com/old-org/old-repo");

            await svc.CheckSourceAsync(src!.Id);

            // Must NOT overwrite NormalizedUrl automatically
            Assert.Equal("https://github.com/old-org/old-repo", src.NormalizedUrl);
            Assert.Equal("https://github.com/new-org/new-repo", src.PendingRenameUrl);
            Assert.True(src.HasPendingRename);

            Assert.True(svc.ConfirmRename(src.Id));
            Assert.Equal("https://github.com/new-org/new-repo", src.NormalizedUrl);
            Assert.False(src.HasPendingRename);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    [Fact]
    public void MaliciousImport_RejectsTraversalUrlsAndCapsCount()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orion-orbit-mal-{Guid.NewGuid():N}.json");
        try
        {
            var svc = new OrbitService(new FakeReleaseService(), storePath: tempPath);
            var entries = new List<object>
            {
                new { NormalizedUrl = "https://github.com/good/app", Name = "Good", PreferredAssetFileName = "../../evil.exe", PreferredAssetPattern = @"C:\evil.msi" },
                new { NormalizedUrl = "file:///C:/Windows/System32/calc.exe", Name = "BadFile" },
                new { NormalizedUrl = "http://github.com/insecure/app", Name = "BadHttp" }
            };
            for (int i = 0; i < 110; i++)
                entries.Add(new { NormalizedUrl = $"https://github.com/org/app{i}", Name = $"App{i}" });

            var json = System.Text.Json.JsonSerializer.Serialize(entries);
            var (imported, skipped) = svc.ImportJson(json);

            Assert.Equal(98, imported); // 1 good + 97 of the 110 (capped at 100 entries evaluated, 2 invalid skipped)
            Assert.Equal(15, skipped);  // 2 invalid + 13 over MaxImportEntries (100)
            var good = svc.GetSources().First(s => s.Name == "Good");
            Assert.Null(good.PreferredAssetFileName);
            Assert.Null(good.PreferredAssetPattern);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    [Fact]
    public async Task BackgroundCheck_IncludesOrbit_RespectsIntervalSharedCapAndIgnoredUpdates()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"orion-orbit-bg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var fakeRel = new FakeReleaseService
            {
                NextResult = new ReleaseFetchResult
                {
                    Versions =
                    [
                        new VersionOption
                        {
                            Stream = UpdateStream.Stable,
                            Version = "2.0.0",
                            Variants = [new AppVariant { FileName = "app-x64.exe", Arch = "x64", PackageType = PackageType.Exe, Url = "https://github.com/o/a/releases/download/2.0/app-x64.exe" }]
                        }
                    ]
                }
            };
            var orbit = new OrbitService(fakeRel, Path.Combine(dir, "orbit.json"));
            var (_, src1, _) = orbit.AddOrUpdateSource("https://github.com/o/a1", "OrbitApp1", checkIntervalHours: 12);
            var (_, src2, _) = orbit.AddOrUpdateSource("https://github.com/o/a2", "OrbitApp2", checkIntervalHours: 12);
            orbit.MarkInstalledVersion(src1!.Id, "1.0.0");
            orbit.MarkInstalledVersion(src2!.Id, "1.0.0");

            var bg = new BackgroundTaskService(new NoopRunner(), Path.Combine(dir, "bg.json"), @"C:\OrionStore\OrionStore.exe");
            bg.SaveSettings(new BackgroundUpdateSettings { Enabled = true, IntervalHours = 12, QuietHoursEnabled = false });

            var catalog = new FakeCatalog(new CatalogLoadResult { Apps = [new AppItem { Id = "cat-1", Name = "Cat", Platform = PlatformType.PC }], SourceName = "GitHub" });
            var installed = new FakeInstalled([]);
            var ignored = new IgnoredUpdatesService(Path.Combine(dir, "ignored.json"));
            ignored.IgnoreVersion(src2.Id, src2.Name, "2.0.0"); // Ignore OrbitApp2 2.0.0

            int notifiedCount = 0;
            var res = await bg.RunBackgroundCheckAsync(catalog, installed, ignored, fakeRel, null, null, c => notifiedCount = c, orbit);

            Assert.True(res.Checked);
            Assert.Equal(1, res.UpdatesFound); // OrbitApp1 only; OrbitApp2 ignored!
            Assert.Equal(1, notifiedCount);

            // Second run immediately: both Orbit sources are within 12h interval -> 0 new lookups, and OrbitApp1 2.0.0 already notified!
            fakeRel.CallCount = 0;
            int notifiedCount2 = 0;
            var res2 = await bg.RunBackgroundCheckAsync(catalog, installed, ignored, fakeRel, null, null, c => notifiedCount2 = c, orbit);
            Assert.True(res2.Checked);
            Assert.Equal(0, fakeRel.CallCount);
            Assert.False(res2.Notified);
            Assert.Equal(0, notifiedCount2);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class FakeReleaseService : IReleaseService
    {
        public int CallCount { get; set; }
        public ReleaseFetchResult NextResult { get; set; } = new();
        public Task<ReleaseFetchResult> FetchReleasesAsync(AppItem app, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(NextResult);
        }
        public Task<RateLimitInfo?> GetGitHubRateLimitAsync(CancellationToken ct = default) => Task.FromResult<RateLimitInfo?>(null);
    }

    private sealed class NoopRunner : IScheduledTaskRunner
    {
        public Task<(int ExitCode, string Output)> RunSchtasksAsync(string arguments, CancellationToken ct = default) => Task.FromResult((0, "OK"));
    }

    private sealed class FakeCatalog(CatalogLoadResult result) : ICatalogService
    {
        public Task<CatalogLoadResult?> LoadCachedCatalogAsync(CancellationToken ct = default) => Task.FromResult<CatalogLoadResult?>(result);
        public Task<CatalogLoadResult> LoadCatalogAsync(CancellationToken ct = default) => Task.FromResult(result);
        public Task<List<AppItem>> LoadShardAsync(string shardKey, CancellationToken ct = default) => Task.FromResult<List<AppItem>>([]);
    }

    private sealed class FakeInstalled(List<InstalledAppInfo> list) : IInstalledAppsService
    {
        public Task<List<InstalledAppInfo>> GetInstalledAppsAsync(CancellationToken ct = default) => Task.FromResult(list);
        public List<(AppItem CatalogApp, InstalledAppInfo InstalledApp)> FindCatalogMatches(IEnumerable<AppItem> catalogApps, IEnumerable<InstalledAppInfo> installedApps) => [];
        public List<UpdateItem> FindAvailableUpdates(IEnumerable<AppItem> catalogApps, IEnumerable<InstalledAppInfo> installedApps) => [];
        public Task<bool> UninstallAsync(InstalledAppInfo app, CancellationToken ct = default) => Task.FromResult(false);
    }
}
