using OrionStore.Models;

namespace OrionStore.Services;

public enum PaletteActionKind
{
    Navigate,
    Refresh
}

public sealed class CommandPaletteItem
{
    public required string Category { get; init; }
    public required string Title { get; init; }
    public string Subtitle { get; init; } = string.Empty;
    public required PaletteActionKind ActionKind { get; init; }
    public string? TargetTag { get; init; }
    public AppItem? TargetApp { get; init; }
}

public static class CommandPaletteService
{
    private static readonly (string Tag, string Label, string Shortcut)[] Pages =
    [
        ("Discover", "Go to Discover", "Ctrl+1"),
        ("Browse", "Go to Browse", "Ctrl+2"),
        ("Updates", "Go to Updates", "Ctrl+3"),
        ("Installed", "Go to Installed", "Ctrl+4"),
        ("Downloads", "Go to Downloads", "Ctrl+5"),
        ("Orbit", "Go to Orbit", "Ctrl+6"),
        ("Ai", "Go to Orion AI", "Ctrl+7"),
        ("Submit", "Go to Submit", ""),
        ("Admin", "Go to Admin", ""),
        ("Settings", "Go to Settings", "")
    ];

    public static List<CommandPaletteItem> FilterAndRank(
        string? query,
        IEnumerable<AppItem> apps,
        int maxAppResults = 15)
    {
        var q = query?.Trim() ?? string.Empty;
        var results = new List<CommandPaletteItem>();

        foreach (var (tag, label, shortcut) in Pages)
        {
            if (string.IsNullOrEmpty(q) ||
                label.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                tag.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new CommandPaletteItem
                {
                    Category = "Page",
                    Title = label,
                    Subtitle = shortcut,
                    ActionKind = PaletteActionKind.Navigate,
                    TargetTag = tag
                });
            }
        }

        var actions = new (string Title, PaletteActionKind Kind, string? Tag)[]
        {
            ("Check for updates", PaletteActionKind.Refresh, "Updates"),
            ("Refresh catalog", PaletteActionKind.Refresh, null),
            ("Open Downloads", PaletteActionKind.Navigate, "Downloads"),
            ("Open Submit an app", PaletteActionKind.Navigate, "Submit"),
            ("Open Orion AI", PaletteActionKind.Navigate, "Ai"),
            ("Open Settings", PaletteActionKind.Navigate, "Settings")
        };

        foreach (var (title, kind, tag) in actions)
        {
            if (string.IsNullOrEmpty(q) || title.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new CommandPaletteItem
                {
                    Category = "Action",
                    Title = title,
                    Subtitle = kind == PaletteActionKind.Refresh ? "Refresh" : "Jump",
                    ActionKind = kind,
                    TargetTag = tag
                });
            }
        }

        if (!string.IsNullOrEmpty(q))
        {
            var appMatches = apps
                .Where(a => !a.Hidden &&
                            (a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                             a.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                             a.Id.Contains(q, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(a => a.Platform == PlatformType.PC)
                .ThenByDescending(a => a.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Clamp(maxAppResults, 1, 50));

            foreach (var app in appMatches)
            {
                results.Add(new CommandPaletteItem
                {
                    Category = app.Platform.ToString(),
                    Title = app.Name,
                    Subtitle = app.Author,
                    ActionKind = PaletteActionKind.Navigate,
                    TargetTag = "AppDetail",
                    TargetApp = app
                });
            }
        }

        return results;
    }
}
