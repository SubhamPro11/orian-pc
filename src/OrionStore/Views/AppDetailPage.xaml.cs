using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using OrionStore.Models;
using Windows.ApplicationModel.DataTransfer;

namespace OrionStore.Views;

public sealed partial class AppDetailPage : Page
{
    public AppItem CurrentApp { get; private set; } = new();
    public string DeviceSwitchMessage => $"Get this on your {CurrentApp.Platform} device";

    public AppDetailPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is AppItem item)
        {
            CurrentApp = item;
        }
    }

    private void OnBackClicked(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }

    private void OnCopyLinkClicked(object sender, RoutedEventArgs e)
    {
        var link = CurrentApp.RepoUrl ?? CurrentApp.DownloadUrl;
        if (string.IsNullOrWhiteSpace(link)) return;
        var pkg = new DataPackage();
        pkg.SetText(link);
        Clipboard.SetContent(pkg);
    }
}
