using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public sealed class UpdateCheckTests
{
    [Theory]
    [InlineData("7-Zip 26.06 (x64)", "7-Zip")]
    [InlineData("ShareX 16.1.0", "ShareX")]
    [InlineData("Flow Launcher (64-bit)", "Flow Launcher")]
    public void NormalizeDisplayName_StripsVersionAndArchSuffixes(string raw, string expected)
    {
        Assert.Equal(expected, InstalledAppsService.NormalizeDisplayName(raw));
    }

    [Fact]
    public void FindAvailableUpdates_MatchesNormalizedRegistryName_AndIgnoresLiteralLatest()
    {
        var svc = new InstalledAppsService();
        var installed = new List<InstalledAppInfo>
        {
            new() { Id = "7zip-reg", DisplayName = "7-Zip 26.06 (x64)", DisplayVersion = "26.06", Source = "Registry (HKLM)" },
            new() { Id = "sharex-reg", DisplayName = "ShareX", DisplayVersion = "16.0.0", Source = "Registry (HKLM)" }
        };

        var catalog = new List<AppItem>
        {
            new() { Id = "7zip", Name = "7-Zip", Platform = PlatformType.PC, Version = "26.07", LatestVersion = "26.07" },
            new() { Id = "sharex", Name = "ShareX", Platform = PlatformType.PC, Version = "Latest", LatestVersion = "Latest" }
        };

        var matches = svc.FindCatalogMatches(catalog, installed);
        Assert.Equal(2, matches.Count);

        var updates = svc.FindAvailableUpdates(catalog, installed);
        var upd = Assert.Single(updates);
        Assert.Equal("7zip", upd.CatalogApp.Id);
        Assert.Equal("26.07", upd.AvailableVersion);
    }
}
