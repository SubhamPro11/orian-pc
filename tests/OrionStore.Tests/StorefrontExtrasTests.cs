using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public class StorefrontExtrasTests
{
    [Fact]
    public void WrappedStatsService_HandlesMonthRollover_Reset_AndStripsLocalFilePaths()
    {
        var path = Path.Combine(Path.GetTempPath(), $"orion-wrapped-{Guid.NewGuid():N}.json");
        try
        {
            var svc = new WrappedStatsService(path);
            var nov = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);
            var dec = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

            svc.RecordEvent("Install", @"C:\Users\Test\Downloads\MyTool.exe", @"C:\Users\Test\Downloads\MyTool.exe", "Local", nov);
            svc.RecordEvent("Install", "app-1", "Zed", "Catalog", dec);
            svc.RecordEvent("Update", "app-1", "Zed", "Catalog", dec);

            var novSum = svc.GetSummary("2026-11");
            Assert.Equal(1, novSum.TotalInstalls);
            Assert.Equal("MyTool", novSum.TopAppName); // File path stripped!

            var decSum = svc.GetSummary("2026-12");
            Assert.Equal(1, decSum.TotalInstalls);
            Assert.Equal(1, decSum.TotalUpdates);

            svc.Reset();
            Assert.Equal(0, svc.GetSummary("2026-12").TotalInstalls);
            Assert.False(File.Exists(path));
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void ThemePaletteService_DerivesWcagAaTintsInDarkAndLightForAll14Palettes()
    {
        Assert.Equal(14, ThemePaletteService.BuiltInPalettes.Length);

        var darkElevatedLum = ThemePaletteService.ComputeRelativeLuminance(0x25, 0x25, 0x25);
        var lightSidebarLum = ThemePaletteService.ComputeRelativeLuminance(0xEF, 0xEF, 0xF3);

        foreach (var p in ThemePaletteService.BuiltInPalettes)
        {
            var (valid, tints, err) = ThemePaletteService.ValidateAndDerivePalette(p.Hex);
            Assert.True(valid, $"Palette {p.Name} ({p.Hex}) failed: {err}");
            Assert.NotNull(tints);
            Assert.True(tints!.WhiteOnAccentRatio >= 4.5);

            Assert.True(ThemePaletteService.TryParseHex(tints.DarkTextHex, out var dtr, out var dtg, out var dtb));
            Assert.True(ThemePaletteService.ComputeContrastRatio(ThemePaletteService.ComputeRelativeLuminance(dtr, dtg, dtb), darkElevatedLum) >= 4.5);

            Assert.True(ThemePaletteService.TryParseHex(tints.DarkIconBorderHex, out var dbr, out var dbg, out var dbb));
            Assert.True(ThemePaletteService.ComputeContrastRatio(ThemePaletteService.ComputeRelativeLuminance(dbr, dbg, dbb), darkElevatedLum) >= 3.0);

            Assert.True(ThemePaletteService.TryParseHex(tints.LightTextHex, out var ltr, out var ltg, out var ltb));
            Assert.True(ThemePaletteService.ComputeContrastRatio(ThemePaletteService.ComputeRelativeLuminance(ltr, ltg, ltb), lightSidebarLum) >= 4.5);

            Assert.True(ThemePaletteService.TryParseHex(tints.LightIconBorderHex, out var lbr, out var lbg, out var lbb));
            Assert.True(ThemePaletteService.ComputeContrastRatio(ThemePaletteService.ComputeRelativeLuminance(lbr, lbg, lbb), lightSidebarLum) >= 3.0);
        }

        // Pale yellow fails white-on-accent 4.5:1
        var (badLight, _, errLight) = ThemePaletteService.ValidateAndDerivePalette("#FFFF99");
        Assert.False(badLight);
        Assert.Contains("WCAG AA", errLight);
    }

    [Fact]
    public void LocalBackupService_StrictSchema_AllOrNothingHalfwayFailure_NewerSchema_AndUndo()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"orion-backup-9b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var settings1 = new UserSettingsService(Path.Combine(dir, "s1.json"));
            settings1.Save(new UserSettings { SelectedTheme = "Light", DownloadParts = 2, AutoUpdateEnabled = true });
            var ignored1 = new IgnoredUpdatesService(Path.Combine(dir, "i1.json"));
            ignored1.IgnoreVersion("app-1", "App One", "2.0.0");
            var orbit1 = new OrbitService(new DummyReleaseService(), Path.Combine(dir, "o1.json"));
            orbit1.AddOrUpdateSource("https://github.com/zed-industries/zed", "Zed");

            var exported = LocalBackupService.ExportJson(settings1, ignored1, orbit1);
            Assert.DoesNotContain("ghp_", exported);
            Assert.DoesNotContain("sk-", exported);

            var settings2 = new UserSettingsService(Path.Combine(dir, "s2.json"));
            settings2.Save(new UserSettings { SelectedTheme = "Dark", DownloadParts = 4 });
            var ignored2 = new IgnoredUpdatesService(Path.Combine(dir, "i2.json"));
            var orbit2 = new OrbitService(new DummyReleaseService(), Path.Combine(dir, "o2.json"));

            // 1. Newer schema version must be rejected
            var newer = """{"SchemaVersion":99,"Settings":{"SelectedTheme":"Light"}}""";
            var (newerOk, _, _) = LocalBackupService.ImportJson(newer, settings2, ignored2, orbit2);
            Assert.False(newerOk);
            Assert.Equal("Dark", settings2.Current.SelectedTheme);

            // 2. Halfway failure (valid settings + ignored, invalid Orbit URL) must NOT mutate anything!
            var halfwayBad = """
            {
              "SchemaVersion": 1,
              "Settings": { "SelectedTheme": "Light" },
              "IgnoredUpdates": [ { "AppId": "x", "AppName": "X", "IgnoredVersion": "1.0" } ],
              "OrbitSources": [ { "NormalizedUrl": "http://evil.com/bad/repo" } ]
            }
            """;
            var (halfOk, _, _) = LocalBackupService.ImportJson(halfwayBad, settings2, ignored2, orbit2);
            Assert.False(halfOk);
            Assert.Equal("Dark", settings2.Current.SelectedTheme);
            Assert.Empty(ignored2.GetAll());
            Assert.Empty(orbit2.GetSources());

            // 3. Valid import (unknown keys ignored, AutoUpdateEnabled forced false) + Undo
            var (ok, _, undo) = LocalBackupService.ImportJson(exported, settings2, ignored2, orbit2);
            Assert.True(ok);
            Assert.NotNull(undo);
            Assert.Equal("Light", settings2.Current.SelectedTheme);
            Assert.False(settings2.Current.AutoUpdateEnabled);
            Assert.Single(ignored2.GetAll());
            Assert.Single(orbit2.GetSources());

            LocalBackupService.UndoImport(undo!, settings2, ignored2, orbit2);
            Assert.Equal("Dark", settings2.Current.SelectedTheme);
            Assert.Empty(ignored2.GetAll());
            Assert.Empty(orbit2.GetSources());

            // 4. Invalid AccentHex in backup warns in preview and falls back to default #5B5FDE
            var badAccentBackup = """{"SchemaVersion":1,"Settings":{"SelectedTheme":"Dark","AccentHex":"#FFFF99"}}""";
            var (prevOk, prevMsg, _) = LocalBackupService.PreviewBackup(badAccentBackup);
            Assert.True(prevOk);
            Assert.Contains("#5B5FDE", prevMsg);
            var (impOk, _, _) = LocalBackupService.ImportJson(badAccentBackup, settings2, ignored2, orbit2);
            Assert.True(impOk);
            Assert.Equal("#5B5FDE", settings2.Current.AccentHex);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class DummyReleaseService : IReleaseService
    {
        public Task<ReleaseFetchResult> FetchReleasesAsync(AppItem app, CancellationToken ct = default) => Task.FromResult(new ReleaseFetchResult());
        public Task<RateLimitInfo?> GetGitHubRateLimitAsync(CancellationToken ct = default) => Task.FromResult<RateLimitInfo?>(null);
    }
}
