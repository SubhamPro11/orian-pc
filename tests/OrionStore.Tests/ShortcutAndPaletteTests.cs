using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public class ShortcutAndPaletteTests
{
    [Fact]
    public void PaletteActions_OnlyAllowNavigateOrRefresh_NeverInstallOrUninstall()
    {
        var allValues = Enum.GetNames<PaletteActionKind>();
        Assert.Equal(["Navigate", "Refresh"], allValues);

        var items = CommandPaletteService.FilterAndRank("", []);
        Assert.NotEmpty(items);
        Assert.All(items, i => Assert.True(i.ActionKind is PaletteActionKind.Navigate or PaletteActionKind.Refresh));
        Assert.Contains(items, i => i.TargetTag == "Ai" && i.Subtitle == "Ctrl+7");
        Assert.Contains(items, i => i.TargetTag == "Submit");
    }

    [Fact]
    public void FilterAndRank_PrioritizesPc_HandlesNonLatin_EmptyInput_AndLargeSets()
    {
        var apps = new List<AppItem>
        {
            new() { Id = "and-1", Name = "Orion Android", Author = "Dev", Platform = PlatformType.Android },
            new() { Id = "pc-1", Name = "Orion PC", Author = "Dev", Platform = PlatformType.PC },
            new() { Id = "dev-1", Name = "ओरियन टूल", Author = "Dev", Platform = PlatformType.PC }
        };
        for (int i = 0; i < 200; i++)
            apps.Add(new AppItem { Id = $"bulk-{i}", Name = $"App {i}", Author = "Bulk", Platform = PlatformType.PC });

        // Empty input returns pages & actions only, no apps
        var empty = CommandPaletteService.FilterAndRank("", apps);
        Assert.DoesNotContain(empty, i => i.TargetTag == "AppDetail");

        // PC ranked above Android for same query
        var orion = CommandPaletteService.FilterAndRank("Orion", apps)
            .Where(i => i.TargetTag == "AppDetail")
            .ToList();
        Assert.Equal(2, orion.Count);
        Assert.Equal("Orion PC", orion[0].Title);
        Assert.Equal("Orion Android", orion[1].Title);

        // Non-Latin Devanagari query
        var dev = CommandPaletteService.FilterAndRank("ओरियन", apps);
        Assert.Contains(dev, i => i.Title == "ओरियन टूल");

        // Large result set is capped cleanly
        var large = CommandPaletteService.FilterAndRank("App", apps, maxAppResults: 15)
            .Where(i => i.TargetTag == "AppDetail")
            .ToList();
        Assert.Equal(15, large.Count);
    }

    [Fact]
    public void EscapeDecisionLogic_RespectsTextBoxDialogAiStreamingAndBackStack()
    {
        Assert.Equal(EscapeAction.ClosePalette, WindowShortcutLogic.ShouldHandleEscape(true, true, true, true, false));
        Assert.Equal(EscapeAction.None, WindowShortcutLogic.ShouldHandleEscape(false, true, false, false, true));
        Assert.Equal(EscapeAction.None, WindowShortcutLogic.ShouldHandleEscape(false, false, true, false, true));
        Assert.Equal(EscapeAction.None, WindowShortcutLogic.ShouldHandleEscape(false, false, false, true, true));
        Assert.Equal(EscapeAction.None, WindowShortcutLogic.ShouldHandleEscape(false, false, false, false, false));
        Assert.Equal(EscapeAction.GoBack, WindowShortcutLogic.ShouldHandleEscape(false, false, false, false, true));

        Assert.Equal("Discover", WindowShortcutLogic.ResolveCtrlNumberTag(1));
        Assert.Equal("Ai", WindowShortcutLogic.ResolveCtrlNumberTag(7));
    }
}
