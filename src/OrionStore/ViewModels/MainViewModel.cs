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
    private readonly ILogService? _logService;

    public MainViewModel(
        ICatalogService catalogService,
        IReleaseService releaseService,
        ICredentialService credentialService,
        IDownloadService downloadService,
        IInstallerService installerService,
        IInstalledAppsService installedAppsService,
        ILogService? logService = null)
    {
        _catalogService = catalogService;
        _releaseService = releaseService;
        _credentialService = credentialService;
        _downloadService = downloadService;
        _installerService = installerService;
        _installedAppsService = installedAppsService;
        _logService = logService;
    }

    public ObservableCollection<DownloadItem> DownloadQueue => _downloadService.Queue;
    public ObservableCollection<InstalledAppInfo> InstalledApps { get; } = [];
    public ObservableCollection<UpdateItem> AvailableUpdates { get; } = [];

    [ObservableProperty] private string _appTitle = "Orion Store";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadCatalogCommand))]
    private bool _isLoading;
    [ObservableProperty] private bool _isOffline;
    [ObservableProperty] private bool _isRateLimited;
    [ObservableProperty] private bool _isMaintenanceMode;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string _catalogSource = "Loading...";
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _updatesCount;
    [ObservableProperty] private AppItem? _selectedApp;
    [ObservableProperty] private StoreConfig? _config;

    public ObservableCollection<AppItem> AllApps { get; } = [];
    public ObservableCollection<AppItem> FilteredApps { get; } = [];
    public ObservableCollection<AppItem> RecentlyUpdatedApps { get; } = [];
    public ObservableCollection<AppItem> MostStarredApps { get; } = [];
    public ObservableCollection<AppItem> HiddenGemsApps { get; } = [];
    [ObservableProperty] private AppItem? _featuredApp;

    // Browse filters
    [ObservableProperty] private PlatformType _selectedPlatform = PlatformType.PC;
    [ObservableProperty] private string _selectedCategory = "All";
    [ObservableProperty] private string _selectedSourceFilter = "All";
    [ObservableProperty] private bool? _isListView = false;

    public ObservableCollection<string> Categories { get; } = ["All"];

    // Settings
    [ObservableProperty] private string _selectedTheme = "Dark";
    [ObservableProperty] private string _installLocation = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrionStore", "Apps");
    [ObservableProperty] private bool _autoUpdateEnabled = true;
    [ObservableProperty] private string _gitHubTokenInput = string.Empty;
    [ObservableProperty] private string _rateLimitStatus = "Not checked";
    [ObservableProperty] private string _settingsStatusMessage = string.Empty;

    public event Action<string, object?>? NavigationRequested;
    public event Action<ElementTheme>? ThemeChangeRequested;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasUpdates => UpdatesCount > 0;
    public bool ShowSkeletons => IsLoading && AllApps.Count == 0;
    public bool ShowGridView => IsListView != true;
    public bool ShowListView => IsListView == true;
    public bool IsPcSelected => SelectedPlatform == PlatformType.PC;
    public bool IsAndroidSelected => SelectedPlatform == PlatformType.Android;
    public bool IsTvSelected => SelectedPlatform == PlatformType.TV;
    public bool HasSelectedInstalledApps => InstalledApps.Any(a => a.IsSelected == true);
    public bool HasNoResults => !IsLoading && string.IsNullOrEmpty(ErrorMessage) && FilteredApps.Count == 0;

    partial void OnUpdatesCountChanged(int value) => OnPropertyChanged(nameof(HasUpdates));
    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));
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
            // 0. Scan local installed apps immediately so Installed is never blank
            await RefreshInstalledAndUpdatesAsync();

            // 1. Show cached catalog immediately if available
            var cached = await _catalogService.LoadCachedCatalogAsync();
            if (cached != null && cached.Apps.Count > 0)
            {
                ApplyCatalogResult(cached);
            }

            // 2. Refresh from remote in background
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

            await RefreshInstalledAndUpdatesAsync();

            var token = _credentialService.GetGitHubToken();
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
            OnPropertyChanged(nameof(HasNoResults));
        }
    }

    private void ApplyCatalogResult(CatalogLoadResult result)
    {
        Config = result.Config;
        IsOffline = result.IsFromCache;
        IsMaintenanceMode = result.Config?.MaintenanceMode ?? false;
        CatalogSource = result.SourceName;
        ErrorMessage = null;

        AllApps.Clear();
        Categories.Clear();
        Categories.Add("All");
        var catSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var app in result.Apps)
        {
            AllApps.Add(app);
            if (!string.IsNullOrWhiteSpace(app.Category) && catSet.Add(app.Category))
            {
                Categories.Add(app.Category);
            }
        }

        PopulateDiscoverCollections();
        ApplyBrowseFilters();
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
    }

    partial void OnSearchQueryChanged(string value) => ApplyBrowseFilters();
    partial void OnSelectedPlatformChanged(PlatformType value)
    {
        OnPropertyChanged(nameof(IsPcSelected));
        OnPropertyChanged(nameof(IsAndroidSelected));
        OnPropertyChanged(nameof(IsTvSelected));
        ApplyBrowseFilters();
    }
    partial void OnSelectedCategoryChanged(string value) => ApplyBrowseFilters();
    partial void OnSelectedSourceFilterChanged(string value) => ApplyBrowseFilters();

    public void ApplyBrowseFilters()
    {
        FilteredApps.Clear();
        IEnumerable<AppItem> query = AllApps;

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var q = SearchQuery.Trim();
            query = query.Where(a =>
                a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Id.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            query = query.Where(a => a.Platform == SelectedPlatform);
        }

        if (!string.IsNullOrWhiteSpace(SelectedCategory) && SelectedCategory != "All")
        {
            query = query.Where(a => a.Category.Equals(SelectedCategory, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(SelectedSourceFilter) && SelectedSourceFilter != "All")
        {
            query = query.Where(a => a.SourceProvider.ToString().Equals(SelectedSourceFilter, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var item in query.Take(120))
        {
            FilteredApps.Add(item);
        }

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

    [RelayCommand]
    public async Task RefreshInstalledAndUpdatesAsync()
    {
        var installed = await _installedAppsService.GetInstalledAppsAsync();
        InstalledApps.Clear();
        foreach (var i in installed) InstalledApps.Add(i);

        var updates = _installedAppsService.FindAvailableUpdates(AllApps, installed);
        AvailableUpdates.Clear();
        foreach (var u in updates) AvailableUpdates.Add(u);
        UpdatesCount = AvailableUpdates.Count;
    }

    public async Task StartDownloadAndInstallAsync(
        AppItem app,
        AppVariant variant,
        Func<string, string, Task<bool>> confirmAsync)
    {
        var dl = await _downloadService.EnqueueAsync(app, variant);
        if (dl.Status == DownloadStatus.Completed)
        {
            await _installerService.InstallAsync(dl, InstallLocation, confirmAsync);
            await RefreshInstalledAndUpdatesAsync();
        }
    }

    public void PauseDownload(Guid id) => _downloadService.Pause(id);
    public Task ResumeDownloadAsync(Guid id) => _downloadService.ResumeAsync(id);
    public void CancelDownload(Guid id) => _downloadService.Cancel(id);
    public Task RetryDownloadAsync(Guid id) => _downloadService.RetryAsync(id);

    public Task<bool> InstallDownloadedAsync(DownloadItem item, Func<string, string, Task<bool>> confirmAsync)
        => _installerService.InstallAsync(item, InstallLocation, confirmAsync);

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
            await _installedAppsService.UninstallAsync(app);
        }
        await RefreshInstalledAndUpdatesAsync();
    }
}
