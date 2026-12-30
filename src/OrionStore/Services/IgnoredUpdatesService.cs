using System.Text.Json;
using OrionStore.Models;

namespace OrionStore.Services;

public interface IIgnoredUpdatesService
{
    IReadOnlyList<IgnoredUpdateEntry> GetAll();
    bool IsIgnored(string appId, string availableVersion);
    void IgnoreVersion(string appId, string appName, string version);
    void Unignore(string appId);
    List<UpdateItem> FilterUpdates(IEnumerable<UpdateItem> updates);
}

public sealed class IgnoredUpdatesService : IIgnoredUpdatesService
{
    private readonly string _filePath;
    private readonly List<IgnoredUpdateEntry> _entries;

    public IgnoredUpdatesService(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "ignored_updates.json");
        _entries = Load();
    }

    public IReadOnlyList<IgnoredUpdateEntry> GetAll() => _entries.ToList();

    public bool IsIgnored(string appId, string availableVersion)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        var entry = _entries.FirstOrDefault(e => string.Equals(e.AppId, appId, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return false;

        // Ignore this specific version (or anything not newer than it) until a newer version arrives
        return !VersionService.IsNewer(availableVersion, entry.IgnoredVersion);
    }

    public void IgnoreVersion(string appId, string appName, string version)
    {
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(version)) return;
        _entries.RemoveAll(e => string.Equals(e.AppId, appId, StringComparison.OrdinalIgnoreCase));
        _entries.Add(new IgnoredUpdateEntry
        {
            AppId = appId.Trim(),
            AppName = string.IsNullOrWhiteSpace(appName) ? appId : appName.Trim(),
            IgnoredVersion = version.Trim(),
            CreatedAtUtc = DateTimeOffset.UtcNow
        });
        Save();
    }

    public void Unignore(string appId)
    {
        if (_entries.RemoveAll(e => string.Equals(e.AppId, appId, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            Save();
        }
    }

    public List<UpdateItem> FilterUpdates(IEnumerable<UpdateItem> updates) =>
        updates.Where(u => !IsIgnored(u.CatalogApp.Id, u.AvailableVersion)).ToList();

    private List<IgnoredUpdateEntry> Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return [];
            return JsonSerializer.Deserialize<List<IgnoredUpdateEntry>>(File.ReadAllText(_filePath)) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void Save()
    {
        try
        {
            BackgroundTaskService.AtomicWriteText(
                _filePath,
                JsonSerializer.Serialize(_entries, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Ignore write errors
        }
    }
}
