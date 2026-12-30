using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using OrionStore.Models;
using OrionStore.Services;

namespace OrionStore.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly ICatalogService _catalogService;
    private readonly IReleaseService _releaseService;
    private readonly ICredentialService _credentialService;
    private readonly IDownloadService _downloadService;
    private readonly IInstallerService _installerService;
    private readonly IInstalledAppsService _installedAppsService;
    private readonly IIgnoredUpdatesService? _ignoredUpdates;
    private readonly IBackgroundTaskService? _backgroundTask;
    private readonly IWinGetService? _winGetService;
    private readonly IOrbitService? _orbitService;
    private readonly WrappedStatsService? _wrappedStats;
    private readonly ILogService? _logService;
    private readonly SemaphoreSlim _refreshUpdatesLock = new(1, 1);
    private CancellationTokenSource? _wingetSearchCts;
    private List<WinGetPackageInfo> _wingetSearchCache = [];

    public MainViewModel(
        ICatalogService catalogService,
        IReleaseService releaseService,
        ICredentialService credentialService,
        IDownloadService downloadService,
        IInstallerService installerService,
        IInstalledAppsService installedAppsService,
        IIgnoredUpdatesService? ignoredUpdates = null,
        IBackgroundTaskService? backgroundTask = null,
        IWinGetService? winGetService = null,
        IOrbitService? orbitService = null,
        WrappedStatsService? wrappedStats = null,
        ILogService? logService = null)
    {
        _catalogService = catalogService;
        _releaseService = releaseService;
        _credentialService = credentialService;
        _downloadService = downloadService;
        _installerService = installerService;
        _installedAppsService = installedAppsService;
        _ignoredUpdates = ignoredUpdates;
        _backgroundTask = backgroundTask;
        _winGetService = winGetService;
        _orbitService = orbitService;
        _wrappedStats = wrappedStats;
        _logService = logService;

        if (_backgroundTask != null)
        {
            _backgroundUpdatesEnabled = _backgroundTask.Settings.Enabled;
            _backgroundIntervalHours = _backgroundTask.Settings.IntervalHours;
            _quietHoursEnabled = _backgroundTask.Settings.QuietHoursEnabled;
            _quietStartHour = _backgroundTask.Settings.QuietStartHour;
            _quietEndHour = _backgroundTask.Settings.QuietEndHour;
            _backgroundLastCheckedText = _backgroundTask.Settings.LastCheckedUtc is { } dt
                ? $"Last checked: {dt.ToLocalTime():g}"
                : "Last checked: Never";
            _backgroundLastError = _backgroundTask.Settings.LastError ?? string.Empty;
        }
        RefreshIgnoredUpdatesList();
        RefreshOrbitSourcesList();
    }

    public ObservableCollection<DownloadItem> DownloadQueue => _downloadService.Queue;
    public BatchObservableCollection<InstalledAppInfo> InstalledApps { get; } = [];
    public BatchObservableCollection<UpdateItem> AvailableUpdates { get; } = [];
    public ObservableCollection<IgnoredUpdateEntry> IgnoredUpdates { get; } = [];
    public ObservableCollection<OrbitSource> OrbitSources { get; } = [];

    public void RefreshOrbitSourcesList()
    {
        OrbitSources.Clear();
        if (_orbitService == null) return;
        foreach (var s in _orbitService.GetSources()) OrbitSources.Add(s);
    }

    public async Task<(bool Success, string? Error)> AddOrbitSourceAsync(
        string repoUrl,
        string? name,
        bool includePreReleases,
        string? fileNameFilter,
        int checkIntervalHours)
    {
        if (_orbitService == null) return (false, "Orbit service unavailable.");

        if (OrbitService.TryNormalizeRepoUrl(repoUrl, out var provider, out var repoPath, out _, out var urlErr))
        {
            var dup = OrbitService.FindCatalogDuplicate(AllApps, provider, repoPath);
            if (dup != null)
            {
                return (false, $"Already in catalog as '{dup.Name}'. Open it from Browse instead.");
            }
        }
        else
        {
            return (false, urlErr);
        }

        var (ok, src, err) = _orbitService.AddOrUpdateSource(repoUrl, name, includePreReleases, fileNameFilter, checkIntervalHours);
        if (!ok || src == null) return (false, err);

        await _orbitService.CheckSourceAsync(src.Id);
        RefreshOrbitSourcesList();
        return (true, null);
    }

    public void ConfirmOrbitInstalledVersion(string id, string version)
    {
        _orbitService?.MarkInstalledVersion(id, version);
        RefreshOrbitSourcesList();
    }

    public void ConfirmOrbitRename(string id)
    {
        _orbitService?.ConfirmRename(id);
        RefreshOrbitSourcesList();
    }

    public void RemoveOrbitSource(string id)
    {
        if (_orbitService == null) return;
        _orbitService.RemoveSource(id);
        RefreshOrbitSourcesList();
    }

    public async Task CheckOrbitSourceAsync(string id)
    {
        if (_orbitService == null) return;
        await _orbitService.CheckSourceAsync(id);
        RefreshOrbitSourcesList();
    }

    public void SelectOrbitPreferredAsset(string id, string fileName)
    {
        _orbitService?.SavePreferredAsset(id, fileName);
        RefreshOrbitSourcesList();
    }

    public void InstallOrbitSource(OrbitSource source)
    {
        var variant = source.SelectedVariant;
        if (variant == null) return;

        var app = source.ToAppItem();
        if (!string.IsNullOrWhiteSpace(source.LatestVersion))
            _orbitService?.MarkInstalledVersion(source.Id, source.LatestVersion);

        _ = _downloadService.EnqueueAsync(app, variant);
        NavigationRequested?.Invoke("Downloads", null);
    }

    public string ExportOrbitJson() => _orbitService?.ExportJson() ?? "[]";
    public (int Imported, int Skipped) ImportOrbitJson(string json)
    {
        if (_orbitService == null) return (0, 0);
        var res = _orbitService.ImportJson(json);
        RefreshOrbitSourcesList();
        return res;
    }

    [ObservableProperty] private bool _backgroundUpdatesEnabled;
    [ObservableProperty] private int _backgroundIntervalHours = 12;
    [ObservableProperty] private bool _quietHoursEnabled;
    [ObservableProperty] private int _quietStartHour = 22;
    [ObservableProperty] private int _quietEndHour = 7;
    [ObservableProperty] private string _backgroundScheduleStatus = string.Empty;
    [ObservableProperty] private string _backgroundLastCheckedText = "Last checked: Never";
    [ObservableProperty] private string _backgroundLastError = string.Empty;

    partial void OnBackgroundUpdatesEnabledChanged(bool value) => _ = SyncBackgroundScheduleAsync();
    partial void OnBackgroundIntervalHoursChanged(int value) => _ = SyncBackgroundScheduleAsync();
    partial void OnQuietHoursEnabledChanged(bool value) => _ = SyncBackgroundScheduleAsync();
    partial void OnQuietStartHourChanged(int value) => _ = SyncBackgroundScheduleAsync();
    partial void OnQuietEndHourChanged(int value) => _ = SyncBackgroundScheduleAsync();

    private async Task SyncBackgroundScheduleAsync()
    {
        if (_backgroundTask == null) return;
        _backgroundTask.SaveSettings(new BackgroundUpdateSettings
        {
            Enabled = BackgroundUpdatesEnabled,
            IntervalHours = BackgroundIntervalHours,
            QuietHoursEnabled = QuietHoursEnabled,
            QuietStartHour = QuietStartHour,
            QuietEndHour = QuietEndHour
        });

        var ok = await _backgroundTask.ApplyScheduleAsync();
        BackgroundScheduleStatus = BackgroundUpdatesEnabled
            ? (ok ? $"Scheduled every {BackgroundIntervalHours}h (Task Scheduler)" : "Could not create scheduled task")
            : "Background schedule removed";
    }

    public void IgnoreUpdate(UpdateItem upd)
    {
        _ignoredUpdates?.IgnoreVersion(upd.CatalogApp.Id, upd.CatalogApp.Name, upd.AvailableVersion);
        AvailableUpdates.Remove(upd);
        UpdatesCount = AvailableUpdates.Count;
        RefreshIgnoredUpdatesList();
        RefreshOrbitSourcesList();
    }

    public void UnignoreUpdate(string appId)
    {
        _ignoredUpdates?.Unignore(appId);
        RefreshIgnoredUpdatesList();
        _ = RefreshInstalledAndUpdatesAsync();
    }

    public void RefreshIgnoredUpdatesList()
    {
        IgnoredUpdates.Clear();
        if (_ignoredUpdates == null) return;
        foreach (var e in _ignoredUpdates.GetAll()) IgnoredUpdates.Add(e);
    }

    [ObservableProperty] private string _appTitle = "Orion Store";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadCatalogCommand))]
    private bool _isLoading;
    [ObservableProperty] private bool _isOffline;
    [ObservableProperty] private bool _isRateLimited;
    [ObservableProperty] private bool _isMaintenanceMode;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string _catalogSource = "Loading...";
    [ObservableProperty] private string _catalogFreshnessText = "Not yet refreshed";
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _updatesCount;
    [ObservableProperty] private AppItem? _selectedApp;
    [ObservableProperty] private StoreConfig? _config;

    public BatchObservableCollection<AppItem> AllApps { get; } = [];
    public BatchObservableCollection<AppItem> FilteredApps { get; } = [];
    public ObservableCollection<AppItem> RecentlyUpdatedApps { get; } = [];
    public ObservableCollection<AppItem> MostStarredApps { get; } = [];
    public ObservableCollection<AppItem> HiddenGemsApps { get; } = [];
    public ObservableCollection<AppItem> RecommendedApps { get; } = [];
    public ObservableCollection<string> PopularCategories { get; } = [];
    [ObservableProperty] private AppItem? _featuredApp;

    // Browse filters
    [ObservableProperty] private PlatformType _selectedPlatform = PlatformType.PC;
    [ObservableProperty] private string _selectedCategory = "All";
    [ObservableProperty] private string _selectedSourceFilter = "All";
    [ObservableProperty] private string _selectedLicenseFilter = "All";
    [ObservableProperty] private string _selectedStreamFilter = "All";
    [ObservableProperty] private string _selectedSort = "Default";
    [ObservableProperty] private bool? _isListView = false;
    [ObservableProperty] private bool? _isCompactDensity = false;

    public void NavigateTo(string tag) => NavigationRequested?.Invoke(tag, null);

    public IEnumerable<AppItem> FindCatalogMatchesForTest(IEnumerable<InstalledAppInfo> installed)
        => _installedAppsService.FindCatalogMatches(AllApps, installed).Select(m => m.CatalogApp);

    public ObservableCollection<string> Categories { get; } = ["All"];
    public ObservableCollection<string> Licenses { get; } = ["All"];
    public ObservableCollection<UpdateItem> TopUpdatePreview { get; } = [];

    // Settings
    [ObservableProperty] private string _selectedTheme = "Dark";
    [ObservableProperty] private string _installLocation = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrionStore", "Apps");
    [ObservableProperty] private bool _autoUpdateEnabled = true;
    [ObservableProperty] private string _gitHubTokenInput = string.Empty;
    [ObservableProperty] private string _virusTotalKeyInput = string.Empty;
    [ObservableProperty] private string _rateLimitStatus = "Not checked";
    [ObservableProperty] private string _settingsStatusMessage = string.Empty;
    [ObservableProperty] private string _vtStatusMessage = string.Empty;
    [ObservableProperty] private string? _winGetStatusMessage;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshInstalledAndUpdatesCommand))]
    private bool _isCheckingUpdates;
    [ObservableProperty] private string _updatesStatusText = "Click Check updates to scan installed Windows apps.";

    [ObservableProperty] private int _downloadParts = 4;
    [ObservableProperty] private int _downloadSpeedLimitKBps;
    [ObservableProperty] private bool _useDnsOverHttps;

    partial void OnDownloadPartsChanged(int value) => _downloadService.Options.MaxParts = Math.Clamp(value, 1, 4);
    partial void OnDownloadSpeedLimitKBpsChanged(int value) => _downloadService.Options.SpeedLimitKBps = Math.Max(0, value);
    partial void OnUseDnsOverHttpsChanged(bool value) => _downloadService.Options.UseDnsOverHttps = value;

    public event Action<string, object?>? NavigationRequested;
    public event Action<ElementTheme>? ThemeChangeRequested;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasWinGetWarning => !string.IsNullOrWhiteSpace(WinGetStatusMessage);
    public bool HasUpdates => UpdatesCount > 0;
    public bool ShowSkeletons => IsLoading && AllApps.Count == 0;
    public bool ShowGridView => IsListView != true;
    public bool ShowListView => IsListView == true;
    public bool IsPcSelected => SelectedPlatform == PlatformType.PC;
    public bool IsAndroidSelected => SelectedPlatform == PlatformType.Android;
    public bool IsTvSelected => SelectedPlatform == PlatformType.TV;
    public bool HasSelectedInstalledApps => InstalledApps.Any(a => a.IsSelected == true);
    public bool ShowSnapshotPlatformNotice =>
        !IsLoading &&
        string.IsNullOrEmpty(ErrorMessage) &&
        CatalogSource == "Embedded Snapshot" &&
        (SelectedPlatform == PlatformType.Android || SelectedPlatform == PlatformType.TV) &&
        FilteredApps.Count == 0;
    public bool HasNoResults => !IsLoading && string.IsNullOrEmpty(ErrorMessage) && !ShowSnapshotPlatformNotice && FilteredApps.Count == 0;

    partial void OnUpdatesCountChanged(int value) => OnPropertyChanged(nameof(HasUpdates));
    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));
    partial void OnWinGetStatusMessageChanged(string? value) => OnPropertyChanged(nameof(HasWinGetWarning));
    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(ShowSkeletons));
    partial void OnIsListViewChanged(bool? value)
    {
        OnPropertyChanged(nameof(ShowGridView));
        OnPropertyChanged(nameof(ShowListView));
    }
    public void NotifyInstalledSelectionChanged() => OnPropertyChanged(nameof(HasSelectedInstalledApps));

    private bool CanLoadCatalog() => !IsLoading;

    [RelayCommand(CanExecute = nameof(CanLoadCatalog))]
    public async Task LoadCatalogAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        ErrorMessage = null;
        IsRateLimited = false;

        try
        {
            // 1. Show cached catalog immediately if available
            var cached = await _catalogService.LoadCachedCatalogAsync();
            if (cached != null && cached.Apps.Count > 0)
            {
                ApplyCatalogResult(cached);
                // Defer remote refresh and installed-app/WinGet scanning until after first frame paints
                await Task.Delay(350);
            }

            // 2. Refresh from remote mirrors (offloaded parsing inside CatalogService)
            var result = await _catalogService.LoadCatalogAsync();
            if (result.Apps.Count > 0)
            {
                ApplyCatalogResult(result);
            }
            else if (AllApps.Count == 0 && !string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                ErrorMessage = result.ErrorMessage;
                IsOffline = result.IsFromCache;
                CatalogSource = result.SourceName;
            }

            // 3. Scan installed apps & updates once in background
            _ = RefreshInstalledAndUpdatesAsync();

            var (vtKey, token) = await Task.Run(() =>
                (_credentialService.GetVirusTotalApiKey(), _credentialService.GetGitHubToken()));
            if (!string.IsNullOrWhiteSpace(vtKey))
            {
                VirusTotalKeyInput = "•••••••• (saved in Credential Manager)";
            }

            if (!string.IsNullOrWhiteSpace(token))
            {
                GitHubTokenInput = "•••••••• (saved in Credential Manager)";
            }
        }
        catch (Exception ex)
        {
            _logService?.LogError("Unhandled error in LoadCatalogAsync", ex);
            if (AllApps.Count == 0)
            {
                ErrorMessage = "Couldn't load the catalog. Check your connection.";
                CatalogSource = "Offline";
            }
        }
        finally
        {
            IsLoading = false;
            if (CatalogSource == "Loading...")
            {
                CatalogSource = AllApps.Count > 0 ? "Catalog" : "Offline";
            }
            OnPropertyChanged(nameof(ShowSkeletons));
            OnPropertyChanged(nameof(ShowSnapshotPlatformNotice));
            OnPropertyChanged(nameof(HasNoResults));
        }
    }

    private void ApplyCatalogResult(CatalogLoadResult result)
    {
        using var perfScope = PerfDiagnostics.Scope("ApplyCatalogResult");
        Config = result.Config;
        IsOffline = result.IsFromCache;
        IsMaintenanceMode = result.Config?.MaintenanceMode ?? false;
        CatalogSource = result.SourceName;
        CatalogFreshnessText = CatalogService.FormatFreshness(result.UpdatedAtUtc, result.SourceName);
        _hiddenCatalogIds = new HashSet<string>(result.HiddenIds, StringComparer.OrdinalIgnoreCase);
        ErrorMessage = null;

        AllApps.ReplaceAll(result.Apps);
        Categories.Clear();
        Categories.Add("All");
        Licenses.Clear();
        Licenses.Add("All");
        var catSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var licSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var app in result.Apps)
        {
            if (!string.IsNullOrWhiteSpace(app.Category) && catSet.Add(app.Category))
            {
                Categories.Add(app.Category);
            }
            if (!string.IsNullOrWhiteSpace(app.License) && licSet.Add(app.License))
            {
                Licenses.Add(app.License);
            }
        }

        PopulateDiscoverCollections();
        ApplyBrowseFilters();
        PerfDiagnostics.MarkFirstCatalogContent(AllApps.Count);
    }

    public async Task<ReleaseFetchResult> LoadAppReleasesAsync(AppItem app, CancellationToken ct = default)
    {
        var res = await _releaseService.FetchReleasesAsync(app, ct);
        if (res.IsRateLimited) IsRateLimited = true;
        return res;
    }

    private void PopulateDiscoverCollections()
    {
        var pcApps = AllApps.Where(a => a.Platform == PlatformType.PC).ToList();
        FeaturedApp = pcApps.FirstOrDefault();

        RecentlyUpdatedApps.Clear();
        foreach (var a in pcApps.Skip(1).Take(3)) RecentlyUpdatedApps.Add(a);

        MostStarredApps.Clear();
        foreach (var a in pcApps.Skip(4).Take(3)) MostStarredApps.Add(a);

        HiddenGemsApps.Clear();
        foreach (var a in pcApps.Skip(7).Take(3)) HiddenGemsApps.Add(a);

        RecommendedApps.Clear();
        foreach (var a in pcApps.Skip(10).Take(6)) RecommendedApps.Add(a);

        PopularCategories.Clear();
        foreach (var cat in pcApps
                     .Where(a => !string.IsNullOrWhiteSpace(a.Category))
                     .GroupBy(a => a.Category, StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(g => g.Count())
                     .Take(8)
                     .Select(g => g.First().Category))
        {
            PopularCategories.Add(cat);
        }
    }

    public void BrowseCategory(string category)
    {
        SelectedPlatform = PlatformType.PC;
        SelectedCategory = category;
        NavigationRequested?.Invoke("Browse", null);
    }

    partial void OnSelectedPlatformChanged(PlatformType value)
    {
        OnPropertyChanged(nameof(IsPcSelected));
        OnPropertyChanged(nameof(IsAndroidSelected));
        OnPropertyChanged(nameof(IsTvSelected));
        ApplyBrowseFilters();
    }
    partial void OnSelectedCategoryChanged(string value) => ApplyBrowseFilters();
    partial void OnSelectedSourceFilterChanged(string value) => ApplyBrowseFilters();
    partial void OnSelectedLicenseFilterChanged(string value) => ApplyBrowseFilters();
    partial void OnSelectedStreamFilterChanged(string value) => ApplyBrowseFilters();
    partial void OnSelectedSortChanged(string value) => ApplyBrowseFilters();

    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _filterRunCts;

    partial void OnSearchQueryChanged(string value)
    {
        _ = ApplyBrowseFiltersDebouncedAsync();
        _ = SearchWinGetDebouncedAsync(value);
        _ = EnsureSearchIndexLoadedAsync();
    }

    private async Task ApplyBrowseFiltersDebouncedAsync()
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        try
        {
            await Task.Delay(120, cts.Token);
            await ApplyBrowseFiltersAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer keystroke
        }
    }

    public async Task ApplyBrowseFiltersAsync(CancellationToken ct = default)
    {
        _filterRunCts?.Cancel();
        _filterRunCts?.Dispose();
        var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _filterRunCts = runCts;

        var snapshot = AllApps.ToList();
        var wg = _wingetSearchCache.ToList();
        var q = SearchQuery;
        var platform = SelectedPlatform;
        var cat = SelectedCategory;
        var src = SelectedSourceFilter;
        var lic = SelectedLicenseFilter;
        var stream = SelectedStreamFilter;
        var sort = SelectedSort;

        List<AppItem> filtered;
        try
        {
            filtered = await Task.Run(() =>
                BrowseFilterService.FilterAndSort(snapshot, wg, q, platform, cat, src, lic, stream, sort, 120),
                runCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (runCts.IsCancellationRequested) return;
        using var perfScope = PerfDiagnostics.Scope("ApplyBrowseFilters", alwaysLog: true);
        FilteredApps.ReplaceAll(filtered);
        OnPropertyChanged(nameof(ShowSnapshotPlatformNotice));
        OnPropertyChanged(nameof(HasNoResults));
    }

    private HashSet<string> _hiddenCatalogIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _searchIndexLoaded;

    private async Task EnsureSearchIndexLoadedAsync()
    {
        if (_searchIndexLoaded) return;
        _searchIndexLoaded = true;
        try
        {
            var indexApps = await _catalogService.LoadSearchIndexAsync();
            if (indexApps.Count > 0 && CatalogService.MergeShardApps(AllApps, indexApps, _hiddenCatalogIds, Categories) > 0)
            {
                ApplyBrowseFilters();
            }
        }
        catch (Exception ex)
        {
            _logService?.LogError("Search index load skipped", ex);
        }
    }

    private async Task SearchWinGetDebouncedAsync(string query)
    {
        _wingetSearchCts?.Cancel();
        _wingetSearchCts?.Dispose();
        _wingetSearchCts = null;

        if (_winGetService == null || string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
        {
            _wingetSearchCache = [];
            return;
        }

        var cts = new CancellationTokenSource();
        _wingetSearchCts = cts;
        try
        {
            await Task.Delay(350, cts.Token);
            var avail = await _winGetService.CheckAvailabilityAsync(cts.Token);
            if (!avail.Available)
            {
                if (avail.IsMissingOrOutdated)
                    WinGetStatusMessage = avail.DiagnosticMessage;
                return;
            }

            _wingetSearchCache = await _winGetService.SearchAsync(query.Trim(), cts.Token);
            if (!cts.IsCancellationRequested)
                ApplyBrowseFilters();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer keystroke
        }
    }

    public void ApplyBrowseFilters()
    {
        using var perfScope = PerfDiagnostics.Scope("ApplyBrowseFilters", alwaysLog: true);
        var filtered = BrowseFilterService.FilterAndSort(
            AllApps,
            _wingetSearchCache,
            SearchQuery,
            SelectedPlatform,
            SelectedCategory,
            SelectedSourceFilter,
            SelectedLicenseFilter,
            SelectedStreamFilter,
            SelectedSort,
            120);
        FilteredApps.ReplaceAll(filtered);

        OnPropertyChanged(nameof(ShowSnapshotPlatformNotice));
        OnPropertyChanged(nameof(HasNoResults));
    }

    public void OpenAppDetail(AppItem app)
    {
        SelectedApp = app;
        NavigationRequested?.Invoke("AppDetail", app);
    }

    public void NavigateToSearch() => NavigationRequested?.Invoke("Browse", null);

    public void ApplyTheme(string themeName)
    {
        SelectedTheme = themeName;
        var theme = themeName switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        ThemeChangeRequested?.Invoke(theme);
    }

    [RelayCommand]
    public void SaveVirusTotalKey()
    {
        if (VirusTotalKeyInput.StartsWith("••", StringComparison.Ordinal))
        {
            VtStatusMessage = "Enter a new key to replace the saved VirusTotal key.";
            return;
        }
        _credentialService.SaveVirusTotalApiKey(VirusTotalKeyInput);
        VtStatusMessage = string.IsNullOrWhiteSpace(VirusTotalKeyInput)
            ? "VirusTotal API key cleared from Windows Credential Manager."
            : "VirusTotal API key saved to Windows Credential Manager.";
    }

    [RelayCommand]
    public async Task SaveGitHubTokenAsync()
    {
        if (GitHubTokenInput.StartsWith("••", StringComparison.Ordinal))
        {
            SettingsStatusMessage = "Enter a new token to replace the saved credential.";
            return;
        }
        _credentialService.SaveGitHubToken(GitHubTokenInput);
        SettingsStatusMessage = string.IsNullOrWhiteSpace(GitHubTokenInput)
            ? "GitHub token cleared from Windows Credential Manager."
            : "GitHub token saved to Windows Credential Manager.";
        await RefreshRateLimitAsync();
    }

    [RelayCommand]
    public async Task RefreshRateLimitAsync()
    {
        var info = await _releaseService.GetGitHubRateLimitAsync();
        if (info == null)
        {
            RateLimitStatus = "Unavailable (offline or network error)";
            return;
        }
        IsRateLimited = info.IsLimited;
        RateLimitStatus = $"{info.Remaining} / {info.Limit} requests remaining";
    }

    private bool CanCheckUpdates() => !IsCheckingUpdates;

    [RelayCommand(CanExecute = nameof(CanCheckUpdates))]
    public async Task RefreshInstalledAndUpdatesAsync()
    {
        if (!await _refreshUpdatesLock.WaitAsync(0))
            return;

        IsCheckingUpdates = true;
        UpdatesStatusText = "Scanning installed apps and checking releases...";

        try
        {
            var catalogSnapshot = AllApps.ToList();
            var installed = await _installedAppsService.GetInstalledAppsAsync();

            // Resolve real release versions for installed catalog apps still marked "Latest"
            var matched = await Task.Run(() =>
                _installedAppsService.FindCatalogMatches(catalogSnapshot, installed)
                    .Select(m => m.CatalogApp)
                    .Distinct()
                    .Where(a => (string.IsNullOrWhiteSpace(a.LatestVersion) ||
                                 a.LatestVersion.Equals("Latest", StringComparison.OrdinalIgnoreCase)) &&
                                a.SourceProvider is SourceProvider.GitHub or SourceProvider.GitLab or SourceProvider.Codeberg)
                    .Take(25)
                    .ToList());

            if (matched.Count > 0)
            {
                using var gate = new SemaphoreSlim(4, 4);
                var tasks = matched.Select(async app =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        var res = await _releaseService.FetchReleasesAsync(app);
                        if (res.IsRateLimited) IsRateLimited = true;
                        var latest = res.Versions.FirstOrDefault();
                        if (latest != null && !string.IsNullOrWhiteSpace(latest.Version))
                        {
                            app.LatestVersion = latest.Version;
                            app.Version = latest.Version;
                            if (latest.Variants.Count > 0)
                            {
                                app.Variants.Clear();
                                app.Variants.AddRange(latest.Variants);
                                app.DownloadUrl = latest.Variants[0].Url;
                            }
                        }
                    }
                    catch
                    {
                        // Ignore individual release lookup failures
                    }
                    finally
                    {
                        gate.Release();
                    }
                });
                await Task.WhenAll(tasks);
            }

            var updates = await Task.Run(() => _installedAppsService.FindAvailableUpdates(catalogSnapshot, installed));

            if (_winGetService != null)
            {
                try
                {
                    var avail = await _winGetService.CheckAvailabilityAsync();
                    if (avail.Available)
                    {
                        var wgInstalled = await _winGetService.GetInstalledAndUpdatesAsync();
                        var existingWingetIds = new HashSet<string>(
                            installed.Where(i => !string.IsNullOrWhiteSpace(i.WinGetId)).Select(i => i.WinGetId!),
                            StringComparer.OrdinalIgnoreCase);

                        foreach (var wg in wgInstalled)
                        {
                            if (!string.IsNullOrWhiteSpace(wg.Id) && !existingWingetIds.Contains(wg.Id))
                            {
                                installed.Add(new InstalledAppInfo
                                {
                                    Id = $"winget:{wg.Id}",
                                    DisplayName = wg.Name,
                                    DisplayVersion = wg.InstalledVersion ?? wg.Version,
                                    Source = "WinGet",
                                    WinGetId = wg.Id
                                });
                                existingWingetIds.Add(wg.Id);
                            }

                            if (!string.IsNullOrWhiteSpace(wg.AvailableVersion) &&
                                !wg.AvailableVersion.Equals("Unknown", StringComparison.OrdinalIgnoreCase) &&
                                !updates.Any(u => string.Equals(u.CatalogApp.WinGetId, wg.Id, StringComparison.OrdinalIgnoreCase)))
                            {
                                var catalogApp = new AppItem
                                {
                                    Id = $"winget:{wg.Id}",
                                    Name = wg.Name,
                                    Author = wg.Publisher,
                                    Version = wg.AvailableVersion,
                                    LatestVersion = wg.AvailableVersion,
                                    Platform = PlatformType.PC,
                                    WinGetId = wg.Id,
                                    WinGetIconUrl = wg.IconUrl
                                };
                                updates.Add(new UpdateItem
                                {
                                    CatalogApp = catalogApp,
                                    InstalledApp = new InstalledAppInfo
                                    {
                                        Id = $"winget:{wg.Id}",
                                        DisplayName = wg.Name,
                                        DisplayVersion = wg.InstalledVersion ?? wg.Version,
                                        Source = "WinGet",
                                        WinGetId = wg.Id
                                    },
                                    AvailableVersion = wg.AvailableVersion
                                });
                            }
                        }
                    }
                    else if (avail.IsMissingOrOutdated)
                    {
                        WinGetStatusMessage = avail.DiagnosticMessage;
                    }
                }
                catch (Exception ex)
                {
                    _logService?.LogError("WinGet refresh failed", ex);
                }
            }

            if (_orbitService != null)
            {
                foreach (var src in _orbitService.GetSources())
                {
                    if (src.LastCheckedUtc == null ||
                        DateTimeOffset.UtcNow - src.LastCheckedUtc.Value >= TimeSpan.FromHours(src.CheckIntervalHours))
                    {
                        await _orbitService.CheckSourceAsync(src.Id);
                    }

                    var orbitInstalled = new InstalledAppInfo
                    {
                        Id = src.Id,
                        DisplayName = src.Name,
                        DisplayVersion = src.DisplayInstalledVersion,
                        Source = "Orbit"
                    };
                    installed.Add(orbitInstalled);

                    if (OrbitService.IsOrbitUpdateAvailable(src))
                    {
                        updates.Add(new UpdateItem
                        {
                            CatalogApp = src.ToAppItem(),
                            InstalledApp = orbitInstalled,
                            AvailableVersion = src.LatestVersion!
                        });
                    }
                }
                RefreshOrbitSourcesList();
            }

            InstalledApps.ReplaceAll(installed.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase));

            var filteredUpdates = _ignoredUpdates != null
                ? _ignoredUpdates.FilterUpdates(updates)
                : updates;
            AvailableUpdates.ReplaceAll(filteredUpdates);
            TopUpdatePreview.Clear();
            foreach (var u in filteredUpdates.Take(3)) TopUpdatePreview.Add(u);
            UpdatesCount = AvailableUpdates.Count;

            UpdatesStatusText = $"Checked {DateTime.Now:HH:mm} · {InstalledApps.Count} installed apps scanned, {UpdatesCount} update(s) available.";
        }
        finally
        {
            IsCheckingUpdates = false;
            _refreshUpdatesLock.Release();
        }
    }

    public async Task StartWinGetInstallAsync(AppItem app, Func<string, string, Task<bool>> confirmAgreementsAsync)
    {
        if (_winGetService == null || string.IsNullOrWhiteSpace(app.WinGetId)) return;

        var avail = await _winGetService.CheckAvailabilityAsync();
        if (!avail.Available)
        {
            WinGetStatusMessage = avail.DiagnosticMessage ?? "WinGet is not available on this PC.";
            return;
        }

        var agreements = await _winGetService.GetAgreementsAsync(app.WinGetId);
        var summary = string.Join("\n\n", agreements.Select(a =>
            string.IsNullOrWhiteSpace(a.Url) ? $"{a.Label}: {a.Text}" : $"{a.Label}: {a.Text}\n{a.Url}"));

        var accepted = await confirmAgreementsAsync($"WinGet Agreements — {app.Name}", summary);
        if (!accepted) return;

        var dlItem = new DownloadItem
        {
            AppId = app.Id,
            AppName = app.Name,
            Version = app.Version,
            FileName = $"{app.WinGetId} (WinGet)",
            IconUrl = app.IconUrl ?? app.WinGetIconUrl,
            GitHubOwner = app.GitHubOwner,
            Status = DownloadStatus.Downloading,
            StatusDetail = "Installing via WinGet..."
        };
        DownloadQueue.Insert(0, dlItem);

        var progress = new Progress<double>(pct =>
        {
            dlItem.ProgressPercent = pct;
            dlItem.StatusDetail = $"Installing via WinGet ({pct:0}%)";
        });

        var result = await _winGetService.InstallAsync(app.WinGetId, agreementsAccepted: true, progress);
        ApplyWinGetResult(app.Name, dlItem, result);
        await RefreshInstalledAndUpdatesAsync();
    }

    public async Task StartWinGetUpgradeAsync(UpdateItem upd, Func<string, string, Task<bool>> confirmAgreementsAsync)
    {
        var pkgId = upd.CatalogApp.WinGetId ?? upd.InstalledApp.WinGetId;
        if (_winGetService == null || string.IsNullOrWhiteSpace(pkgId)) return;

        var agreements = await _winGetService.GetAgreementsAsync(pkgId);
        var summary = string.Join("\n\n", agreements.Select(a =>
            string.IsNullOrWhiteSpace(a.Url) ? $"{a.Label}: {a.Text}" : $"{a.Label}: {a.Text}\n{a.Url}"));

        var accepted = await confirmAgreementsAsync($"Update {upd.CatalogApp.Name} via WinGet?", summary);
        if (!accepted) return;

        var dlItem = new DownloadItem
        {
            AppId = upd.CatalogApp.Id,
            AppName = upd.CatalogApp.Name,
            Version = upd.AvailableVersion,
            FileName = $"{pkgId} (WinGet)",
            IconUrl = upd.CatalogApp.IconUrl ?? upd.CatalogApp.WinGetIconUrl,
            Status = DownloadStatus.Downloading,
            StatusDetail = "Updating via WinGet..."
        };
        DownloadQueue.Insert(0, dlItem);

        var progress = new Progress<double>(pct =>
        {
            dlItem.ProgressPercent = pct;
            dlItem.StatusDetail = $"Updating via WinGet ({pct:0}%)";
        });

        var result = await _winGetService.UpgradeAsync(pkgId, agreementsAccepted: true, progress);
        ApplyWinGetResult(upd.CatalogApp.Name, dlItem, result);
        if (result.Success)
            _wrappedStats?.RecordEvent("Update", upd.CatalogApp.Id, upd.CatalogApp.Name, "WinGet");
        await RefreshInstalledAndUpdatesAsync();
    }

    private void ApplyWinGetResult(string appName, DownloadItem dlItem, WinGetOperationResult result)
    {
        if (result.Cancelled)
        {
            dlItem.Status = DownloadStatus.Cancelled;
            dlItem.StatusDetail = "Cancelled";
        }
        else if (result.Success)
        {
            dlItem.ProgressPercent = 100;
            dlItem.Status = DownloadStatus.Completed;
            dlItem.StatusDetail = result.RebootRequired ? "Installed (restart required)" : "Installed via WinGet";
            if (result.RebootRequired)
                WinGetStatusMessage = $"Restart required to finish installing {appName}.";
        }
        else
        {
            dlItem.Status = DownloadStatus.Failed;
            dlItem.ErrorMessage = result.ErrorMessage;
            dlItem.StatusDetail = "WinGet failed";
            WinGetStatusMessage = result.ErrorMessage ?? $"WinGet operation failed for {appName}.";
        }
    }

    public async Task StartDownloadAndInstallAsync(
        AppItem app,
        AppVariant variant,
        Func<string, string, Task<bool>> confirmAsync)
    {
        var dl = await _downloadService.EnqueueAsync(app, variant);
        if (dl.Status == DownloadStatus.Completed)
        {
            var installedOk = await _installerService.InstallAsync(dl, InstallLocation, confirmAsync);
            if (installedOk)
            {
                var srcLabel = app.Id.StartsWith("orbit:", StringComparison.OrdinalIgnoreCase) ? "Orbit" : "Catalog";
                _wrappedStats?.RecordEvent("Install", app.Id, app.Name, srcLabel);
            }
            await RefreshInstalledAndUpdatesAsync();
        }
    }

    public MonthlyWrappedSummary GetMonthlyWrappedSummary()
        => _wrappedStats?.GetSummary() ?? new MonthlyWrappedSummary { MonthKey = DateTimeOffset.Now.ToString("yyyy-MM") };

    public void ResetWrappedStats() => _wrappedStats?.Reset();

    public (bool Valid, string? Error) TryApplyAccentHex(string hex)
    {
        var (valid, tints, err) = ThemePaletteService.ValidateAndDerivePalette(hex);
        if (!valid || tints == null) return (false, err);

        var a11y = new Windows.UI.ViewManagement.AccessibilitySettings();
        if (a11y.HighContrast)
            return (true, "High Contrast is active; custom accent is ignored.");

        if (ThemePaletteService.TryParseHex(tints.AccentHex, out var r, out var g, out var b))
        {
            var color = Windows.UI.Color.FromArgb(255, r, g, b);
            var res = Application.Current.Resources;
            foreach (var key in new[] { "OrionAccentBrush", "AccentButtonBackground", "ToggleSwitchFillOn", "ToggleButtonBackgroundChecked", "NavigationViewSelectionIndicatorForeground" })
            {
                if (res[key] is Microsoft.UI.Xaml.Media.SolidColorBrush brush)
                    brush.Color = color;
            }

            bool isDark = SelectedTheme != "Light";
            var textHex = isDark ? tints.DarkTextHex : tints.LightTextHex;
            var borderHex = isDark ? tints.DarkIconBorderHex : tints.LightIconBorderHex;
            if (ThemePaletteService.TryParseHex(textHex, out var tr, out var tg, out var tb) &&
                res["OrionAccentTextBrush"] is Microsoft.UI.Xaml.Media.SolidColorBrush textBrush)
            {
                textBrush.Color = Windows.UI.Color.FromArgb(255, tr, tg, tb);
            }
            if (ThemePaletteService.TryParseHex(borderHex, out var br, out var bg, out var bb) &&
                res["OrionAccentBorderBrush"] is Microsoft.UI.Xaml.Media.SolidColorBrush borderBrush)
            {
                borderBrush.Color = Windows.UI.Color.FromArgb(255, br, bg, bb);
            }
        }
        return (true, null);
    }

    public void PauseDownload(Guid id) => _downloadService.Pause(id);
    public Task ResumeDownloadAsync(Guid id) => _downloadService.ResumeAsync(id);
    public void CancelDownload(Guid id) => _downloadService.Cancel(id);
    public Task RetryDownloadAsync(Guid id) => _downloadService.RetryAsync(id);

    public Task<bool> InstallDownloadedAsync(DownloadItem item, Func<string, string, Task<bool>> confirmAsync)
        => _installerService.InstallAsync(item, InstallLocation, confirmAsync);

    public async Task<bool> InstallLocalFileAsync(string filePath, Func<string, string, Task<bool>> confirmAsync)
    {
        var pkgType = CatalogParser.DeterminePackageType(filePath);
        if (pkgType == PackageType.Unknown) return false;

        var fileName = Path.GetFileName(filePath);
        var item = new DownloadItem
        {
            AppId = $"local:{Path.GetFileNameWithoutExtension(fileName)}",
            AppName = Path.GetFileNameWithoutExtension(fileName),
            Version = "Local",
            FileName = fileName,
            LocalFilePath = filePath,
            PackageType = pkgType,
            Status = DownloadStatus.Completed,
            StatusDetail = "Local file"
        };

        DownloadQueue.Insert(0, item);
        var ok = await _installerService.InstallAsync(item, InstallLocation, confirmAsync);
        if (ok) await RefreshInstalledAndUpdatesAsync();
        return ok;
    }

    public async Task BatchUninstallSelectedAsync(Func<string, string, Task<bool>> confirmAsync)
    {
        var selected = InstalledApps.Where(a => a.IsSelected == true).ToList();
        if (selected.Count == 0) return;
        var ok = await confirmAsync(
            $"Uninstall {selected.Count} app(s)?",
            $"This will uninstall: {string.Join(", ", selected.Select(s => s.DisplayName))}.");
        if (!ok) return;

        foreach (var app in selected)
        {
            if (app.Source == "WinGet" && !string.IsNullOrWhiteSpace(app.WinGetId) && _winGetService != null)
            {
                var res = await _winGetService.UninstallAsync(app.WinGetId);
                if (res.RebootRequired)
                    WinGetStatusMessage = $"Restart required to finish uninstalling {app.DisplayName}.";
                else if (!res.Success)
                    WinGetStatusMessage = res.ErrorMessage;
            }
            else
            {
                await _installedAppsService.UninstallAsync(app);
            }
        }
        await RefreshInstalledAndUpdatesAsync();
    }
}
