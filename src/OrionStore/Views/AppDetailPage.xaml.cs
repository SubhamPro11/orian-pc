using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using OrionStore.Models;
using OrionStore.Services;
using OrionStore.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace OrionStore.Views;

public sealed partial class AppDetailPage : Page
{
    public MainViewModel MainVm { get; }
    public AppItem CurrentApp { get; private set; } = new();
    public string DeviceSwitchMessage => $"Get this on your {CurrentApp.Platform} device";

    public AppDetailPage()
    {
        MainVm = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is AppItem item)
        {
            CurrentApp = item;
            Bindings.Update();
            await LoadReleaseNotesAsync(item);
        }
    }

    private async Task LoadReleaseNotesAsync(AppItem app)
    {
        ReleaseLoadingRing.IsActive = true;
        ReleaseLoadingRing.Visibility = Visibility.Visible;
        try
        {
            var res = await MainVm.LoadAppReleasesAsync(app);
            var latest = res.Versions.FirstOrDefault();
            if (latest != null)
            {
                if (!string.IsNullOrWhiteSpace(latest.Version))
                    LatestVersionText.Text = latest.Version;
                ReleaseNotesText.Text = string.IsNullOrWhiteSpace(latest.ReleaseNotes)
                    ? "No release notes provided for this version."
                    : latest.ReleaseNotes;
            }
            else
            {
                ReleaseNotesText.Text = "Release notes are not available for this entry.";
            }
        }
        catch
        {
            ReleaseNotesText.Text = "Could not load release notes.";
        }
        finally
        {
            ReleaseLoadingRing.IsActive = false;
            ReleaseLoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    private void OnBackClicked(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }

    private async void OnInstallClicked(object sender, RoutedEventArgs e)
    {
        if (!CurrentApp.IsPcApp) return;

        if (CurrentApp.SourceProvider == SourceProvider.WinGet && !string.IsNullOrWhiteSpace(CurrentApp.WinGetId))
        {
            await MainVm.StartWinGetInstallAsync(CurrentApp, ConfirmDialogAsync);
            return;
        }

        var variant = CurrentApp.Variants.FirstOrDefault() ?? new AppVariant
        {
            Arch = "x64",
            Url = CurrentApp.DownloadUrl,
            FileName = Path.GetFileName(CurrentApp.DownloadUrl.Split('?')[0]),
            PackageType = CatalogParser.DeterminePackageType(CurrentApp.DownloadUrl)
        };

        await MainVm.StartDownloadAndInstallAsync(CurrentApp, variant, ConfirmDialogAsync);
    }

    private async void OnOpenRepoClicked(object sender, RoutedEventArgs e)
    {
        var link = CurrentApp.RepoUrl ?? CurrentApp.OfficialSite ?? CurrentApp.DownloadUrl;
        if (Uri.TryCreate(link, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            await Launcher.LaunchUriAsync(uri);
        }
    }

    private void OnCopyLinkClicked(object sender, RoutedEventArgs e)
    {
        var link = CurrentApp.RepoUrl ?? CurrentApp.DownloadUrl;
        if (string.IsNullOrWhiteSpace(link)) return;
        var pkg = new DataPackage();
        pkg.SetText(link);
        Clipboard.SetContent(pkg);
    }

    private async Task<bool> ConfirmDialogAsync(string title, string message)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = "Confirm",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }
}
