using OrionStore.Models;

namespace OrionStore.Services;

public static class BrowseFilterService
{
    public static List<AppItem> FilterAndSort(
        IReadOnlyList<AppItem> allApps,
        IReadOnlyList<WinGetPackageInfo> wingetResults,
        string? searchQuery,
        PlatformType selectedPlatform,
        string? selectedCategory,
        string? selectedSourceFilter,
        string? selectedLicenseFilter,
        string? selectedStreamFilter,
        string? selectedSort,
        int limit = 120)
    {
        IEnumerable<AppItem> query = wingetResults.Count > 0 && !string.IsNullOrWhiteSpace(searchQuery)
            ? WinGetHelpers.MergeCatalogAndWinGet(allApps, wingetResults)
            : allApps;

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var q = searchQuery.Trim();
            query = query.Where(a =>
                a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Id.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            query = query.Where(a => a.Platform == selectedPlatform);
        }

        if (!string.IsNullOrWhiteSpace(selectedCategory) && selectedCategory != "All")
        {
            query = query.Where(a => a.Category.Equals(selectedCategory, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(selectedSourceFilter) && selectedSourceFilter != "All")
        {
            query = query.Where(a => a.SourceProvider.ToString().Equals(selectedSourceFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(selectedLicenseFilter) && selectedLicenseFilter != "All")
        {
            query = query.Where(a => a.License.Equals(selectedLicenseFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(selectedStreamFilter) && selectedStreamFilter != "All")
        {
            query = query.Where(a =>
                (a.AvailableVersions.Count > 0 && a.AvailableVersions.Any(v => v.Stream.ToString().Equals(selectedStreamFilter, StringComparison.OrdinalIgnoreCase))) ||
                VersionService.DetectStream(a.DownloadUrl, a.Version, false).ToString().Equals(selectedStreamFilter, StringComparison.OrdinalIgnoreCase));
        }

        query = selectedSort switch
        {
            "Name (A–Z)" => query.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
            "Name (Z–A)" => query.OrderByDescending(a => a.Name, StringComparer.OrdinalIgnoreCase),
            "Source" => query.OrderBy(a => a.SourceProvider.ToString(), StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
            _ => query
        };

        return query.Take(limit).ToList();
    }
}
