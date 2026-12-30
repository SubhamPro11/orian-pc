using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OrionStore.Models;

namespace OrionStore.Services;

public sealed class WrappedEvent
{
    public string MonthKey { get; init; } = DateTimeOffset.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    public string Kind { get; init; } = "Install"; // "Install" or "Update"
    public string AppId { get; init; } = string.Empty;
    public string AppName { get; init; } = string.Empty;
    public string Source { get; init; } = "Catalog";
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class MonthlyWrappedSummary
{
    public string MonthKey { get; init; } = string.Empty;
    public int TotalInstalls { get; init; }
    public int TotalUpdates { get; init; }
    public string TopAppName { get; init; } = "None yet";
    public string TopSource { get; init; } = "None yet";
}

public sealed class WrappedStatsService
{
    private readonly string _path;
    private readonly List<WrappedEvent> _events = [];
    private readonly Lock _lock = new();

    public WrappedStatsService(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "wrapped_stats.json");
        Load();
    }

    public void RecordEvent(string kind, string appId, string appName, string source, DateTimeOffset? now = null)
    {
        var ts = now ?? DateTimeOffset.UtcNow;
        // Never store file paths for local installs
        var safeName = Path.GetFileNameWithoutExtension(appName);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "Local App";
        var safeId = appId.Contains('\\') || appId.Contains('/') ? "local" : appId;

        lock (_lock)
        {
            _events.Add(new WrappedEvent
            {
                MonthKey = ts.ToLocalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture),
                Kind = kind,
                AppId = safeId,
                AppName = safeName,
                Source = source,
                TimestampUtc = ts
            });
            if (_events.Count > 1000)
                _events.RemoveRange(0, _events.Count - 1000);
            Save();
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _events.Clear();
            try
            {
                if (File.Exists(_path)) File.Delete(_path);
            }
            catch { }
        }
    }

    public MonthlyWrappedSummary GetSummary(string? monthKey = null)
    {
        var key = monthKey ?? DateTimeOffset.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        lock (_lock)
        {
            var monthEvents = _events.Where(e => e.MonthKey == key).ToList();
            if (monthEvents.Count == 0)
            {
                return new MonthlyWrappedSummary { MonthKey = key };
            }

            var topApp = monthEvents
                .GroupBy(e => e.AppName, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault() ?? "None yet";

            var topSource = monthEvents
                .GroupBy(e => e.Source, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault() ?? "None yet";

            return new MonthlyWrappedSummary
            {
                MonthKey = key,
                TotalInstalls = monthEvents.Count(e => e.Kind.Equals("Install", StringComparison.OrdinalIgnoreCase)),
                TotalUpdates = monthEvents.Count(e => e.Kind.Equals("Update", StringComparison.OrdinalIgnoreCase)),
                TopAppName = topApp,
                TopSource = topSource
            };
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var loaded = JsonSerializer.Deserialize<List<WrappedEvent>>(File.ReadAllText(_path));
            if (loaded != null) _events.AddRange(loaded);
        }
        catch { }
    }

    private void Save()
    {
        try
        {
            BackgroundTaskService.AtomicWriteText(
                _path,
                JsonSerializer.Serialize(_events, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

public sealed record AccentPalette(string Id, string Name, string Hex);

public sealed class DerivedAccentTints
{
    public required string AccentHex { get; init; }
    public required string DarkTextHex { get; init; }
    public required string DarkIconBorderHex { get; init; }
    public required string LightTextHex { get; init; }
    public required string LightIconBorderHex { get; init; }
    public double WhiteOnAccentRatio { get; init; }
}

public static class ThemePaletteService
{
    public static AccentPalette[] BuiltInPalettes { get; } =
    [
        new("orion-indigo", "Orion Indigo (Default)", "#5B5FDE"),
        new("cobalt", "Cobalt Blue", "#2B5CE0"),
        new("azure", "Azure Slate", "#1B6EC2"),
        new("teal", "Deep Teal", "#0E7490"),
        new("emerald", "Emerald", "#157F4D"),
        new("forest", "Forest Green", "#256D3B"),
        new("olive", "Olive Moss", "#4D6B1A"),
        new("bronze", "Warm Bronze", "#9A5B13"),
        new("crimson", "Crimson", "#C42B3B"),
        new("rose", "Deep Rose", "#B83268"),
        new("plum", "Plum", "#8238B5"),
        new("violet", "Royal Violet", "#6A42C2"),
        new("graphite", "Graphite Steel", "#4B5563"),
        new("charcoal", "Zinc Slate", "#52525B")
    ];

    public static bool TryParseHex(string? rawHex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(rawHex)) return false;
        var s = rawHex.Trim().TrimStart('#');
        if (s.Length != 6) return false;
        return byte.TryParse(s[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
               byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
               byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
    }

    public static double ComputeRelativeLuminance(byte r, byte g, byte b)
    {
        static double Linear(byte c)
        {
            double s = c / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
    }

    public static double ComputeContrastRatio(double lum1, double lum2)
    {
        var hi = Math.Max(lum1, lum2);
        var lo = Math.Min(lum1, lum2);
        return (hi + 0.05) / (lo + 0.05);
    }

    private static string DeriveTintForMinContrast(byte r, byte g, byte b, double refLum, bool lighten, double minRatio)
    {
        for (int step = 0; step <= 100; step++)
        {
            double t = step / 100.0;
            byte nr = lighten ? (byte)Math.Round(r + (255 - r) * t) : (byte)Math.Round(r * (1.0 - t));
            byte ng = lighten ? (byte)Math.Round(g + (255 - g) * t) : (byte)Math.Round(g * (1.0 - t));
            byte nb = lighten ? (byte)Math.Round(b + (255 - b) * t) : (byte)Math.Round(b * (1.0 - t));
            var lum = ComputeRelativeLuminance(nr, ng, nb);
            if (ComputeContrastRatio(lum, refLum) >= minRatio)
            {
                return $"#{nr:X2}{ng:X2}{nb:X2}";
            }
        }
        return lighten ? "#FFFFFF" : "#000000";
    }

    public static (bool Valid, DerivedAccentTints? Tints, string? Error) ValidateAndDerivePalette(string? hex)
    {
        if (!TryParseHex(hex, out var r, out var g, out var b))
            return (false, null, "Enter a 6-digit hex color like #5B5FDE.");

        var accentLum = ComputeRelativeLuminance(r, g, b);
        var whiteOnAccent = ComputeContrastRatio(1.0, accentLum);
        if (whiteOnAccent < 4.5)
        {
            return (false, null,
                $"Rejected {hex}: white text on this accent has contrast {whiteOnAccent:F2}:1, which fails WCAG AA (minimum 4.5:1).");
        }

        // Lightest dark surface is #252525; darkest light surface is #EFEFF3.
        var darkElevatedLum = ComputeRelativeLuminance(0x25, 0x25, 0x25);
        var lightSidebarLum = ComputeRelativeLuminance(0xEF, 0xEF, 0xF3);

        var tints = new DerivedAccentTints
        {
            AccentHex = $"#{r:X2}{g:X2}{b:X2}",
            DarkTextHex = DeriveTintForMinContrast(r, g, b, darkElevatedLum, lighten: true, minRatio: 4.5),
            DarkIconBorderHex = DeriveTintForMinContrast(r, g, b, darkElevatedLum, lighten: true, minRatio: 3.0),
            LightTextHex = DeriveTintForMinContrast(r, g, b, lightSidebarLum, lighten: false, minRatio: 4.5),
            LightIconBorderHex = DeriveTintForMinContrast(r, g, b, lightSidebarLum, lighten: false, minRatio: 3.0),
            WhiteOnAccentRatio = whiteOnAccent
        };

        return (true, tints, null);
    }
}

public sealed class LocalBackupPayload
{
    public int SchemaVersion { get; set; } = 1;
    public DateTimeOffset ExportedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public UserSettings? Settings { get; set; }
    public List<IgnoredUpdateEntry> IgnoredUpdates { get; set; } = [];
    public List<OrbitSource> OrbitSources { get; set; } = [];
}

public sealed class BackupUndoSnapshot
{
    public required string PreviousSettingsJson { get; init; }
    public required List<IgnoredUpdateEntry> PreviousIgnored { get; init; }
    public required string PreviousOrbitJson { get; init; }
}

public static class LocalBackupService
{
    public const int MaxBackupBytes = 512 * 1024;
    public const int SupportedSchemaVersion = 1;

    public static string ExportJson(
        UserSettingsService settings,
        IIgnoredUpdatesService ignoredUpdates,
        IOrbitService orbit)
    {
        var payload = new LocalBackupPayload
        {
            SchemaVersion = SupportedSchemaVersion,
            ExportedAtUtc = DateTimeOffset.UtcNow,
            Settings = settings.Current,
            IgnoredUpdates = ignoredUpdates.GetAll().ToList(),
            OrbitSources = orbit.GetSources().ToList()
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    public static (bool Valid, string Summary, LocalBackupPayload? Payload) PreviewBackup(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || System.Text.Encoding.UTF8.GetByteCount(json) > MaxBackupBytes)
            return (false, "Backup file is empty or exceeds 512 KB.", null);

        LocalBackupPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<LocalBackupPayload>(
                json,
                new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
                });
        }
        catch (JsonException)
        {
            return (false, "Backup file is not valid JSON.", null);
        }

        if (payload == null || payload.SchemaVersion != SupportedSchemaVersion)
            return (false, $"Unsupported backup schema version ({payload?.SchemaVersion ?? 0}).", null);

        if (payload.Settings != null && !UserSettingsService.ValidateInstallLocation(payload.Settings.InstallLocation).Valid)
            return (false, "Backup contains an invalid or system install location.", null);

        foreach (var entry in payload.IgnoredUpdates.Take(200))
        {
            if (string.IsNullOrWhiteSpace(entry.AppId) || entry.AppId.Length > 128 ||
                string.IsNullOrWhiteSpace(entry.AppName) || entry.AppName.Length > 128 ||
                string.IsNullOrWhiteSpace(entry.IgnoredVersion) || entry.IgnoredVersion.Length > 64)
            {
                return (false, "Backup contains an invalid ignored-update entry.", null);
            }
        }

        foreach (var src in payload.OrbitSources.Take(OrbitService.MaxImportEntries))
        {
            if (!OrbitService.TryNormalizeRepoUrl(src.NormalizedUrl, out _, out _, out _, out var err))
            {
                return (false, $"Backup contains an invalid Orbit URL: {err}", null);
            }
        }

        var accentNote = string.Empty;
        if (payload.Settings != null &&
            !string.IsNullOrWhiteSpace(payload.Settings.AccentHex) &&
            !ThemePaletteService.ValidateAndDerivePalette(payload.Settings.AccentHex).Valid)
        {
            accentNote = " Note: invalid AccentHex will fall back to default #5B5FDE.";
        }

        return (true, $"Schema v{payload.SchemaVersion}: {payload.IgnoredUpdates.Count} ignored update(s), {payload.OrbitSources.Count} Orbit source(s).{accentNote}", payload);
    }

    public static (bool Success, string Summary, BackupUndoSnapshot? UndoSnapshot) ImportJson(
        string json,
        UserSettingsService settings,
        IIgnoredUpdatesService ignoredUpdates,
        IOrbitService orbit)
    {
        var (valid, previewSummary, payload) = PreviewBackup(json);
        if (!valid || payload == null)
            return (false, previewSummary, null);

        // Capture previous state for all-or-nothing undo before mutating anything
        var undo = new BackupUndoSnapshot
        {
            PreviousSettingsJson = settings.ExportJson(),
            PreviousIgnored = ignoredUpdates.GetAll().ToList(),
            PreviousOrbitJson = orbit.ExportJson()
        };

        if (payload.Settings != null)
            settings.ImportJson(JsonSerializer.Serialize(payload.Settings));

        foreach (var entry in payload.IgnoredUpdates.Take(200))
            ignoredUpdates.IgnoreVersion(entry.AppId.Trim(), entry.AppName.Trim(), entry.IgnoredVersion.Trim());

        orbit.ImportJson(JsonSerializer.Serialize(payload.OrbitSources));
        return (true, $"Imported backup ({previewSummary}). Background updates remain off until you enable them.", undo);
    }

    public static void UndoImport(
        BackupUndoSnapshot snapshot,
        UserSettingsService settings,
        IIgnoredUpdatesService ignoredUpdates,
        IOrbitService orbit)
    {
        settings.ImportJson(snapshot.PreviousSettingsJson);
        foreach (var cur in ignoredUpdates.GetAll().ToList())
            ignoredUpdates.Unignore(cur.AppId);
        foreach (var prev in snapshot.PreviousIgnored)
            ignoredUpdates.IgnoreVersion(prev.AppId, prev.AppName, prev.IgnoredVersion);
        foreach (var cur in orbit.GetSources().ToList())
            orbit.RemoveSource(cur.Id);
        orbit.ImportJson(snapshot.PreviousOrbitJson);
    }
}
