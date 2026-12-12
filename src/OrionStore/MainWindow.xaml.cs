using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OrionStore.ViewModels;
using OrionStore.Views;
using Windows.Graphics;
using WinRT.Interop;

namespace OrionStore;

public sealed partial class MainWindow : Window
{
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

    private void OnSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        ViewModel.SearchQuery = args.QueryText;
        NavigateByTag("Browse");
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
            ContentFrame.Navigate(typeof(AppDetailPage), parameter);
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
            "Submit" => typeof(SubmitPage),
            "Admin" => typeof(AdminPage),
            "Settings" => typeof(SettingsPage),
            _ => typeof(DiscoverPage)
        };

        if (ContentFrame.CurrentSourcePageType != pageType || parameter != null)
        {
            ContentFrame.Navigate(pageType, parameter);
        }
    }
}
