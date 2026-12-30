using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using OrionStore.Models;
using OrionStore.Services;
using OrionStore.ViewModels;
using OrionStore.Views;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.System;
using WinRT.Interop;

namespace OrionStore;

public sealed partial class MainWindow : Window
{
    private readonly List<string> _recentSearches = [];

    public MainViewModel ViewModel { get; }

    public MainWindow()
    {
        ViewModel = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
        InitializeComponent();

        ConfigureWindow();

        ViewModel.NavigationRequested += OnNavigationRequested;
        ViewModel.ThemeChangeRequested += theme => RootGrid.RequestedTheme = theme;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.UpdatesCount))
            {
                UpdatesBadge.Value = ViewModel.UpdatesCount;
                UpdatesBadge.Visibility = ViewModel.UpdatesCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        };

        RootNavView.SelectedItem = RootNavView.MenuItems[0];
        _ = ViewModel.LoadCatalogAsync();
    }

    private void ConfigureWindow()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var hWnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hWnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.Title = "Orion Store";
        appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        appWindow.Resize(new SizeInt32(1280, 800));

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            appWindow.SetIcon(iconPath);
        }

        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 900;
            presenter.PreferredMinimumHeight = 600;
        }
    }

    private void OnFocusSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        TitleSearchBox.Focus(FocusState.Programmatic);
        args.Handled = true;
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        var query = sender.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(query))
        {
            sender.ItemsSource = _recentSearches.Take(5).ToList();
            return;
        }

        var matches = ViewModel.AllApps
            .Where(a => !a.Hidden &&
                        (a.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                         a.Author.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .Take(8)
            .Select(a => $"{a.Name} — {a.Author}")
            .ToList();

        sender.ItemsSource = matches;
    }

    private void OnSearchSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is not string selected) return;
        var appName = selected.Split(" — ")[0];
        var match = ViewModel.AllApps.FirstOrDefault(a => a.Name.Equals(appName, StringComparison.OrdinalIgnoreCase));
        if (match != null)
        {
            RecordSearch(match.Name);
            ViewModel.OpenAppDetail(match);
        }
        else
        {
            sender.Text = selected;
            ViewModel.SearchQuery = selected;
            NavigateByTag("Browse");
        }
    }

    private void OnSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = args.QueryText?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(query))
        {
            RecordSearch(query);
        }

        if (args.ChosenSuggestion is string chosen)
        {
            var appName = chosen.Split(" — ")[0];
            var match = ViewModel.AllApps.FirstOrDefault(a => a.Name.Equals(appName, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                ViewModel.OpenAppDetail(match);
                return;
            }
        }

        ViewModel.SearchQuery = query;
        NavigateByTag("Browse");
    }

    private void RecordSearch(string query)
    {
        _recentSearches.RemoveAll(s => s.Equals(query, StringComparison.OrdinalIgnoreCase));
        _recentSearches.Insert(0, query);
        if (_recentSearches.Count > 8) _recentSearches.RemoveAt(_recentSearches.Count - 1);
    }

    private async void OnOpenGitHubClicked(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri("https://github.com/SubhamPro11/orian-pc"));
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            NavigateByTag(tag);
        }
    }

    private void OnNavigationRequested(string tag, object? parameter)
    {
        if (tag == "AppDetail")
        {
            ContentFrame.Navigate(typeof(AppDetailPage), parameter, new DrillInNavigationTransitionInfo());
            return;
        }
        NavigateByTag(tag, parameter);
    }

    private void NavigateByTag(string tag, object? parameter = null)
    {
        var pageType = tag switch
        {
            "Discover" => typeof(DiscoverPage),
            "Browse" => typeof(BrowsePage),
            "Updates" => typeof(UpdatesPage),
            "Installed" => typeof(InstalledPage),
            "Downloads" => typeof(DownloadsPage),
            "Orbit" => typeof(OrbitPage),
            "Ai" => typeof(AiPage),
            "Submit" => typeof(SubmitPage),
            "Admin" => typeof(AdminPage),
            "Settings" => typeof(SettingsPage),
            _ => typeof(DiscoverPage)
        };

        SyncSidebarSelection(tag);

        if (ContentFrame.CurrentSourcePageType != pageType || parameter != null)
        {
            ContentFrame.Navigate(pageType, parameter, new EntranceNavigationTransitionInfo());
        }
    }

    public void OpenUpdatesFromNotification()
    {
        NavigateByTag("Updates");
    }

    public async void HandleLocalInstallerFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        if (CatalogParser.DeterminePackageType(filePath) == PackageType.Unknown) return;

        NavigateByTag("Downloads");
        await ViewModel.InstallLocalFileAsync(filePath, ConfirmLocalInstallAsync);
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
        }
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var file = items.OfType<StorageFile>()
            .FirstOrDefault(f => CatalogParser.DeterminePackageType(f.Path) != PackageType.Unknown);
        if (file != null)
        {
            HandleLocalInstallerFile(file.Path);
        }
    }

    private async Task<bool> ConfirmLocalInstallAsync(string title, string message)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = "Install",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    private void SyncSidebarSelection(string tag)
    {
        var allItems = RootNavView.MenuItems
            .Concat(RootNavView.FooterMenuItems)
            .OfType<NavigationViewItem>();

        var target = allItems.FirstOrDefault(i => string.Equals(i.Tag as string, tag, StringComparison.OrdinalIgnoreCase));
        if (target != null && !ReferenceEquals(RootNavView.SelectedItem, target))
        {
            RootNavView.SelectedItem = target;
        }
    }
}
