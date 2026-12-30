using OrionStore.Models;

namespace OrionStore.Services;

public sealed class PrimaryActionResult
{
    public string Label { get; init; } = "Install";
    public bool CanReinstall { get; init; }
    public bool IsDownloading { get; init; }
}

public static class AppDetailLogic
{
    public static PrimaryActionResult ResolvePrimaryAction(
        bool isPcApp,
        string appId,
        string appName,
        IEnumerable<DownloadItem> downloads,
        IEnumerable<UpdateItem> updates,
        IEnumerable<InstalledAppInfo> installed)
    {
        if (!isPcApp)
            return new PrimaryActionResult { Label = "Switch device" };

        var activeDl = downloads.FirstOrDefault(d =>
            d.AppId.Equals(appId, StringComparison.OrdinalIgnoreCase) &&
            d.Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Verifying);
        if (activeDl != null)
        {
            return new PrimaryActionResult
            {
                Label = $"Downloading ({activeDl.ProgressPercent:F0}%)",
                IsDownloading = true
            };
        }

        var hasValidUpdate = updates.Any(u =>
            u.CatalogApp.Id.Equals(appId, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(u.InstalledApp.DisplayVersion) &&
            !u.InstalledApp.DisplayVersion.Equals("unknown", StringComparison.OrdinalIgnoreCase));
        if (hasValidUpdate)
        {
            return new PrimaryActionResult { Label = "Update" };
        }

        var isInstalled = installed.Any(i =>
            i.Id.Equals(appId, StringComparison.OrdinalIgnoreCase) ||
            i.DisplayName.Equals(appName, StringComparison.OrdinalIgnoreCase));
        if (isInstalled)
        {
            return new PrimaryActionResult { Label = "Open", CanReinstall = true };
        }

        return new PrimaryActionResult { Label = "Install" };
    }
}
