using System.Text.Json;
using System.Text.Json.Serialization;

namespace OrionStore.Services;

public sealed class UserSettings
{
    public bool FirstRunCompleted { get; set; }
    public string SelectedTheme { get; set; } = "Dark";
    public string InstallLocation { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OrionStore",
        "Apps");
    public bool WinGetEnabled { get; set; } = true;
    public bool AutoUpdateEnabled { get; set; } = true;
    public int DownloadParts { get; set; } = 4;
    public int DownloadSpeedLimitKBps { get; set; }
    public bool UseDnsOverHttps { get; set; }
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 800;
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public bool IsMaximized { get; set; }
    public string AccentHex { get; set; } = "#5B5FDE";
}

public static class WindowStateHelper
{
    public static (int X, int Y, int Width, int Height, bool IsMaximized) NormalizeBounds(
        int? x,
        int? y,
        int width,
        int height,
        bool isMaximized,
        IReadOnlyList<(int X, int Y, int Width, int Height)> monitors)
    {
        var primary = monitors.Count > 0 ? monitors[0] : (X: 0, Y: 0, Width: 1920, Height: 1080);
        int w = Math.Clamp(width, 900, Math.Max(900, primary.Width));
        int h = Math.Clamp(height, 600, Math.Max(600, primary.Height));

        if (!x.HasValue || !y.HasValue)
        {
            return (primary.X + Math.Max(0, (primary.Width - w) / 2),
                    primary.Y + Math.Max(0, (primary.Height - h) / 2),
                    w, h, isMaximized);
        }

        // Check if at least a 100x100 title-bar region intersects any monitor
        bool visibleOnAny = monitors.Any(m =>
            x.Value + 100 > m.X &&
            x.Value < m.X + m.Width - 100 &&
            y.Value >= m.Y &&
            y.Value < m.Y + m.Height - 60);

        if (!visibleOnAny)
        {
            return (primary.X + Math.Max(0, (primary.Width - w) / 2),
                    primary.Y + Math.Max(0, (primary.Height - h) / 2),
                    w, h, isMaximized);
        }

        return (x.Value, y.Value, w, h, isMaximized);
    }
}

public sealed class UserSettingsService
{
    private readonly string _path;
    public UserSettings Current { get; private set; }

    public UserSettingsService(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "user_settings.json");
        Current = Load();
    }

    public static (bool Valid, string? NormalizedPath, string? Error) ValidateInstallLocation(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return (false, null, "Install folder cannot be empty.");

        var trimmed = rawPath.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) || !Path.IsPathRooted(trimmed))
            return (false, null, "Install folder must be an absolute path without '..'.");

        string full;
        try
        {
            full = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return (false, null, "Invalid install folder path.");
        }

        var blockedRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        };

        foreach (var root in blockedRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var normRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Equals(normRoot, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return (false, null, "Choose a user-writable folder instead of a Windows system directory.");
            }
        }

        return (true, full, null);
    }

    public void Save(UserSettings settings)
    {
        settings.WindowWidth = Math.Max(900, settings.WindowWidth);
        settings.WindowHeight = Math.Max(600, settings.WindowHeight);
        settings.DownloadParts = Math.Clamp(settings.DownloadParts, 1, 4);
        settings.DownloadSpeedLimitKBps = Math.Max(0, settings.DownloadSpeedLimitKBps);
        if (!ValidateInstallLocation(settings.InstallLocation).Valid)
        {
            settings.InstallLocation = new UserSettings().InstallLocation;
        }
        Current = settings;
        try
        {
            BackgroundTaskService.AtomicWriteText(
                _path,
                JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public string ExportJson()
        => JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true });

    public bool ImportJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 64 * 1024) return false;
        try
        {
            var opts = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
            };
            var loaded = JsonSerializer.Deserialize<UserSettings>(json, opts);
            if (loaded == null) return false;

            var (validPath, normPath, _) = ValidateInstallLocation(loaded.InstallLocation);
            var safe = new UserSettings
            {
                FirstRunCompleted = Current.FirstRunCompleted,
                SelectedTheme = loaded.SelectedTheme is "Dark" or "Light" or "Default" ? loaded.SelectedTheme : Current.SelectedTheme,
                InstallLocation = validPath && normPath != null ? normPath : Current.InstallLocation,
                WinGetEnabled = loaded.WinGetEnabled,
                // Never auto-enable background update tasks from an untrusted import without user consent
                AutoUpdateEnabled = false,
                DownloadParts = Math.Clamp(loaded.DownloadParts, 1, 4),
                DownloadSpeedLimitKBps = Math.Max(0, loaded.DownloadSpeedLimitKBps),
                UseDnsOverHttps = loaded.UseDnsOverHttps,
                WindowWidth = Math.Max(900, loaded.WindowWidth),
                WindowHeight = Math.Max(600, loaded.WindowHeight),
                WindowX = loaded.WindowX,
                WindowY = loaded.WindowY,
                IsMaximized = loaded.IsMaximized,
                AccentHex = ThemePaletteService.ValidateAndDerivePalette(loaded.AccentHex).Valid ? loaded.AccentHex : Current.AccentHex
            };
            Save(safe);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private UserSettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(_path));
                if (loaded != null) return loaded;
            }
        }
        catch { }
        return new UserSettings();
    }
}
