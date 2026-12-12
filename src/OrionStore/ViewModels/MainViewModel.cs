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

    public MainViewModel(
        ICatalogService catalogService,
        IReleaseService releaseService,
        ICredentialService credentialService)
    {
        _catalogService = catalogService;
        _releaseService = releaseService;
        _credentialService = credentialService;
    }

    [ObservableProperty] private string _appTitle = "Orion Store";
    [ObservableProperty] private bool _isLoading;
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
    public bool HasNoResults => !IsLoading && string.IsNullOrEmpty(ErrorMessage) && FilteredApps.Count == 0;

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));

    [RelayCommand]
    public async Task LoadCatalogAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        IsOffline = false;
        IsRateLimited = false;

        try
        {
            var result = await _catalogService.LoadCatalogAsync();
            Config = result.Config;
            IsOffline = result.IsFromCache;
            IsMaintenanceMode = result.Config?.MaintenanceMode ?? false;
            CatalogSource = result.SourceName;

            if (!string.IsNullOrWhiteSpace(result.ErrorMessage) && result.Apps.Count == 0)
            {
                ErrorMessage = result.ErrorMessage;
            }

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

            var token = _credentialService.GetGitHubToken();
            if (!string.IsNullOrWhiteSpace(token))
            {
                GitHubTokenInput = "•••••••• (saved in Credential Manager)";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(HasNoResults));
        }
    }

    private void PopulateDiscoverCollections()
    {
        var pcApps = AllApps.Where(a => a.Platform == PlatformType.PC).ToList();
        FeaturedApp = pcApps.FirstOrDefault() ?? AllApps.FirstOrDefault();

        RecentlyUpdatedApps.Clear();
        foreach (var a in pcApps.Skip(1).Take(3)) RecentlyUpdatedApps.Add(a);

        MostStarredApps.Clear();
        foreach (var a in pcApps.Skip(4).Take(3)) MostStarredApps.Add(a);

        HiddenGemsApps.Clear();
        foreach (var a in AllApps.Where(a => a.Platform != PlatformType.PC).Take(3)) HiddenGemsApps.Add(a);
    }

    partial void OnSearchQueryChanged(string value) => ApplyBrowseFilters();
    partial void OnSelectedPlatformChanged(PlatformType value) => ApplyBrowseFilters();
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
}
