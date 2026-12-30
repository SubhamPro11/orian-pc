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
    private readonly UserSettingsService _userSettings;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();

    public MainViewModel ViewModel { get; }

    public MainWindow()
    {
        using var perfScope = PerfDiagnostics.Scope("MainWindow.ctor");
        var services = ((App)Application.Current).Services;
        ViewModel = services.GetRequiredService<MainViewModel>();
        _userSettings = services.GetRequiredService<UserSettingsService>();
        InitializeComponent();
        PerfDiagnostics.AttachUI(DispatcherQueue);

        ConfigureWindow();

        RootGrid.Loaded += async (_, _) => await ShowFirstRunIfNeededAsync();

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
        ViewModel.DownloadQueue.CollectionChanged += (_, _) => UpdateDownloadsBadge();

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
        var s = _userSettings.Current;
        ViewModel.SelectedTheme = s.SelectedTheme;
        ViewModel.TryApplyAccentHex(s.AccentHex);
        var displays = DisplayArea.FindAll();
        var monitorRects = new List<(int X, int Y, int Width, int Height)>();
        for (int i = 0; i < displays.Count; i++)
        {
            var wa = displays[i].WorkArea;
            monitorRects.Add((wa.X, wa.Y, wa.Width, wa.Height));
        }

        var (nx, ny, nw, nh, isMax) = WindowStateHelper.NormalizeBounds(
            s.WindowX, s.WindowY, s.WindowWidth, s.WindowHeight, s.IsMaximized, monitorRects);

        appWindow.Resize(new SizeInt32(nw, nh));
        appWindow.Move(new PointInt32(nx, ny));

        if (isMax && appWindow.Presenter is OverlappedPresenter maxPresenter)
        {
            maxPresenter.Maximize();
        }

        Closed += (_, _) =>
        {
            PerfDiagnostics.Shutdown();
            var cur = _userSettings.Current;
            if (appWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Maximized)
            {
                cur.IsMaximized = true;
            }
            else
            {
                cur.IsMaximized = false;
                cur.WindowWidth = appWindow.Size.Width;
                cur.WindowHeight = appWindow.Size.Height;
                cur.WindowX = appWindow.Position.X;
                cur.WindowY = appWindow.Position.Y;
            }
            _userSettings.Save(cur);
        };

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
        if (CommandPaletteOverlay.Visibility == Visibility.Visible)
        {
            CloseCommandPalette();
        }
        else
        {
            OpenCommandPalette();
        }
        args.Handled = true;
    }

    private object? _prePaletteFocus;

    private void OnShortcutPageAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        var num = sender.Key switch
        {
            VirtualKey.Number1 => 1,
            VirtualKey.Number2 => 2,
            VirtualKey.Number3 => 3,
            VirtualKey.Number4 => 4,
            VirtualKey.Number5 => 5,
            VirtualKey.Number6 => 6,
            VirtualKey.Number7 => 7,
            _ => 0
        };
        var tag = WindowShortcutLogic.ResolveCtrlNumberTag(num);
        if (tag != null)
        {
            CloseCommandPalette();
            NavigateByTag(tag);
            args.Handled = true;
        }
    }

    private void OnEscapeAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        var focused = RootGrid.XamlRoot != null ? FocusManager.GetFocusedElement(RootGrid.XamlRoot) : null;
        bool isTextBoxFocused = focused is TextBox or PasswordBox or AutoSuggestBox;
        bool isDialogOpen = RootGrid.XamlRoot != null &&
                            Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot)
                                .Any(p => p.Child is ContentDialog);
        bool isAiStreaming = ((App)Application.Current).Services.GetService<IOrionAiService>()?.IsStreaming ?? false;

        var action = WindowShortcutLogic.ShouldHandleEscape(
            CommandPaletteOverlay.Visibility == Visibility.Visible,
            isTextBoxFocused,
            isDialogOpen,
            isAiStreaming,
            ContentFrame.CanGoBack);

        if (action == EscapeAction.ClosePalette)
        {
            CloseCommandPalette();
            args.Handled = true;
        }
        else if (action == EscapeAction.GoBack)
        {
            ContentFrame.GoBack();
            SyncSidebarToCurrentPage();
            args.Handled = true;
        }
    }

    private void SyncSidebarToCurrentPage()
    {
        var tag = ContentFrame.CurrentSourcePageType switch
        {
            var t when t == typeof(DiscoverPage) => "Discover",
            var t when t == typeof(BrowsePage) => "Browse",
            var t when t == typeof(UpdatesPage) => "Updates",
            var t when t == typeof(InstalledPage) => "Installed",
            var t when t == typeof(DownloadsPage) => "Downloads",
            var t when t == typeof(OrbitPage) => "Orbit",
            var t when t == typeof(AiPage) => "Ai",
            var t when t == typeof(SubmitPage) => "Submit",
            var t when t == typeof(AdminPage) => "Admin",
            var t when t == typeof(SettingsPage) => "Settings",
            _ => null
        };
        if (tag != null) SyncSidebarSelection(tag);
    }

    private void OpenCommandPalette()
    {
        using var _ = PerfDiagnostics.Scope("OpenCommandPalette", alwaysLog: true);
        _prePaletteFocus = RootGrid.XamlRoot != null ? FocusManager.GetFocusedElement(RootGrid.XamlRoot) : null;
        PaletteInputBox.Text = string.Empty;
        FilterCommandPalette(string.Empty);
        CommandPaletteOverlay.Visibility = Visibility.Visible;
        PaletteInputBox.Focus(FocusState.Programmatic);
    }

    private void CloseCommandPalette()
    {
        if (CommandPaletteOverlay.Visibility != Visibility.Visible) return;
        CommandPaletteOverlay.Visibility = Visibility.Collapsed;
        if (_prePaletteFocus is Control ctrl)
        {
            ctrl.Focus(FocusState.Programmatic);
        }
        _prePaletteFocus = null;
    }

    private void FilterCommandPalette(string query)
    {
        using var _ = PerfDiagnostics.Scope("FilterCommandPalette", alwaysLog: true);
        var results = CommandPaletteService.FilterAndRank(query, ViewModel.AllApps);
        PaletteResultsList.ItemsSource = results;
        PaletteLiveStatus.Text = $"{results.Count} command or app result(s)";
        if (results.Count > 0) PaletteResultsList.SelectedIndex = 0;
    }

    private void ExecutePaletteItem(CommandPaletteItem item)
    {
        CloseCommandPalette();
        if (item.ActionKind == PaletteActionKind.Refresh)
        {
            if (item.TargetTag == "Updates")
            {
                NavigateByTag("Updates");
                _ = ViewModel.RefreshInstalledAndUpdatesAsync();
            }
            else
            {
                _ = ViewModel.LoadCatalogAsync();
            }
            return;
        }

        if (item.TargetTag == "AppDetail" && item.TargetApp != null)
        {
            ViewModel.OpenAppDetail(item.TargetApp);
        }
        else if (!string.IsNullOrWhiteSpace(item.TargetTag))
        {
            NavigateByTag(item.TargetTag);
        }
    }

    private void OnPaletteOverlayKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Focus trap: keep Tab cycling between PaletteInputBox and PaletteResultsList while open
        if (e.Key == VirtualKey.Tab && CommandPaletteOverlay.Visibility == Visibility.Visible)
        {
            var focused = RootGrid.XamlRoot != null ? FocusManager.GetFocusedElement(RootGrid.XamlRoot) : null;
            if (ReferenceEquals(focused, PaletteInputBox))
                PaletteResultsList.Focus(FocusState.Programmatic);
            else
                PaletteInputBox.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
    }

    private void OnPaletteTextChanged(object sender, TextChangedEventArgs e)
    {
        FilterCommandPalette(PaletteInputBox.Text);
    }

    private void OnPaletteKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Down && PaletteResultsList.Items.Count > 0)
        {
            PaletteResultsList.SelectedIndex = Math.Min(PaletteResultsList.SelectedIndex + 1, PaletteResultsList.Items.Count - 1);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Up && PaletteResultsList.Items.Count > 0)
        {
            PaletteResultsList.SelectedIndex = Math.Max(PaletteResultsList.SelectedIndex - 1, 0);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter && PaletteResultsList.SelectedItem is CommandPaletteItem item)
        {
            ExecutePaletteItem(item);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            CloseCommandPalette();
            e.Handled = true;
        }
    }

    private void OnPaletteItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CommandPaletteItem item)
        {
            ExecutePaletteItem(item);
        }
    }

    private void OnPaletteBackdropPressed(object sender, PointerRoutedEventArgs e) => CloseCommandPalette();
    private void OnPaletteCardPressed(object sender, PointerRoutedEventArgs e) => e.Handled = true;

    private CancellationTokenSource? _titleSearchCts;

    private async void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        _titleSearchCts?.Cancel();
        _titleSearchCts?.Dispose();
        _titleSearchCts = null;

        var query = sender.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(query))
        {
            sender.ItemsSource = _recentSearches.Take(5).ToList();
            return;
        }

        var cts = new CancellationTokenSource();
        _titleSearchCts = cts;
        try
        {
            await Task.Delay(120, cts.Token);
            var snapshot = ViewModel.AllApps.ToList();
            var matches = await Task.Run(() =>
                snapshot
                    .Where(a => !a.Hidden &&
                                (a.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                 a.Author.Contains(query, StringComparison.OrdinalIgnoreCase)))
                    .Take(8)
                    .Select(a => $"{a.Name} — {a.Author}")
                    .ToList(),
                cts.Token);

            if (!cts.IsCancellationRequested)
            {
                using var _ = PerfDiagnostics.Scope("TitleBarSearchTextChanged", alwaysLog: true);
                sender.ItemsSource = matches;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer keystroke
        }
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

    private void UpdateDownloadsBadge()
    {
        var active = ViewModel.DownloadQueue.Count(d => d.Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Verifying or DownloadStatus.Installing);
        DownloadsBadge.Value = active;
        DownloadsBadge.Visibility = active > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ShowFirstRunIfNeededAsync()
    {
        var s = _userSettings.Current;
        if (s.FirstRunCompleted || RootGrid.XamlRoot == null) return;

        var themeBox = new ComboBox { Header = "Theme", SelectedIndex = 0, Width = 200 };
        themeBox.Items.Add("Dark");
        themeBox.Items.Add("Light");
        themeBox.Items.Add("Default");

        var installBox = new TextBox { Header = "Install Location", Text = s.InstallLocation };
        var wingetToggle = new ToggleSwitch { Header = "Enable WinGet integration", IsOn = s.WinGetEnabled };
        var updatesToggle = new ToggleSwitch { Header = "Enable background update notifications", IsOn = ViewModel.BackgroundUpdatesEnabled };

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = "Configure your initial preferences. You can change these anytime in Settings.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(themeBox);
        panel.Children.Add(installBox);
        panel.Children.Add(wingetToggle);
        panel.Children.Add(updatesToggle);

        var dlg = new ContentDialog
        {
            Title = "Welcome to Orion Store",
            Content = panel,
            PrimaryButtonText = "Get started",
            CloseButtonText = "Skip",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        var res = await dlg.ShowAsync();
        if (res == ContentDialogResult.Primary)
        {
            ViewModel.SelectedTheme = themeBox.SelectedItem as string ?? "Dark";
            var (validPath, normPath, _) = UserSettingsService.ValidateInstallLocation(installBox.Text);
            if (validPath && normPath != null)
            {
                ViewModel.InstallLocation = normPath;
                s.InstallLocation = normPath;
            }
            ViewModel.BackgroundUpdatesEnabled = updatesToggle.IsOn;
            s.SelectedTheme = ViewModel.SelectedTheme;
            s.WinGetEnabled = wingetToggle.IsOn;
            s.AutoUpdateEnabled = updatesToggle.IsOn;
        }
        s.FirstRunCompleted = true;
        _userSettings.Save(s);
    }

    private void OnNavigationRequested(string tag, object? parameter)
    {
        if (tag == "AppDetail")
        {
            NavigationTransitionInfo transition = _uiSettings.AnimationsEnabled
                ? new DrillInNavigationTransitionInfo()
                : new SuppressNavigationTransitionInfo();
            ContentFrame.Navigate(typeof(AppDetailPage), parameter, transition);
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
            PerfDiagnostics.BeginNavigation(tag);
            using var _ = PerfDiagnostics.Scope($"Navigate:{tag}");
            NavigationTransitionInfo transition = _uiSettings.AnimationsEnabled
                ? new EntranceNavigationTransitionInfo()
                : new SuppressNavigationTransitionInfo();
            ContentFrame.Navigate(pageType, parameter, transition);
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
