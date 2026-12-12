using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public sealed class WinGetTests
{
    [Fact]
    public void MergeCatalogAndWinGet_MergesOnlyOnConfirmedPackageId_NeverOnNameAlone()
    {
        var catalog = new List<AppItem>
        {
            new()
            {
                Id = "sharex",
                Name = "ShareX",
                Platform = PlatformType.PC,
                GitHubRepo = "ShareX/ShareX",
                WinGetId = "ShareX.ShareX"
            },
            new()
            {
                Id = "7zip-custom",
                Name = "7-Zip",
                Platform = PlatformType.PC,
                DownloadUrl = "https://example.com/7z.exe"
                // No WinGetId -> must NOT merge on name alone!
            }
        };

        var winget = new List<WinGetPackageInfo>
        {
            new()
            {
                Id = "ShareX.ShareX",
                Name = "ShareX",
                Publisher = "ShareX Team",
                Version = "16.1.0",
                IconUrl = "https://winget.example/sharex.png"
            },
            new()
            {
                Id = "7zip.7zip",
                Name = "7-Zip",
                Publisher = "Igor Pavlov",
                Version = "24.08"
            }
        };

        var merged = WinGetHelpers.MergeCatalogAndWinGet(catalog, winget);

        Assert.Equal(3, merged.Count);
        Assert.Equal("https://winget.example/sharex.png", merged[0].WinGetIconUrl);
        Assert.Equal(SourceProvider.GitHub, merged[0].SourceProvider);

        var wg7zip = Assert.Single(merged, a => a.WinGetId == "7zip.7zip");
        Assert.Equal(SourceProvider.WinGet, wg7zip.SourceProvider);
        Assert.Equal("WinGet", wg7zip.Category);
    }

    [Theory]
    [InlineData("v1.30.320", true)]
    [InlineData("v1.4.10173", true)]
    [InlineData("v1.2.10691", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsWingetVersionSupported_ValidatesMinimumVersion(string? raw, bool expected)
    {
        Assert.Equal(expected, WinGetHelpers.IsWingetVersionSupported(raw, out _));
    }

    [Fact]
    public void MapCliExitCode_HandlesSuccessRebootRequiredAndFailure()
    {
        var ok = WinGetHelpers.MapCliExitCode(0, null, usedCliFallback: true, "COM failed");
        Assert.True(ok.Success);
        Assert.False(ok.RebootRequired);
        Assert.True(ok.UsedCliFallback);

        var reboot = WinGetHelpers.MapCliExitCode(3010, null, usedCliFallback: false, null);
        Assert.True(reboot.Success);
        Assert.True(reboot.RebootRequired);

        var fail = WinGetHelpers.MapCliExitCode(-1978335212, "No package found", usedCliFallback: true, "COM failed");
        Assert.False(fail.Success);
        Assert.Equal("No package found", fail.ErrorMessage);
    }

    [Fact]
    public void ParseCliTable_ParsesUpgradeOutput()
    {
        var output = """
            Name           Id             Version   Available Source
            -------------------------------------------------------
            7-Zip 24.07    7zip.7zip      24.07     24.08     winget
            Git            Git.Git        2.45.0    2.46.0    winget
            2 upgrades available.
            """;

        var items = WinGetHelpers.ParseCliTable(output, isUpgradeTable: true);
        Assert.Equal(2, items.Count);
        Assert.Equal("7zip.7zip", items[0].Id);
        Assert.Equal("24.07", items[0].InstalledVersion);
        Assert.Equal("24.08", items[0].AvailableVersion);
    }
}
