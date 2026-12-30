using System.ComponentModel;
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

public sealed partial class AppDetailPage : Page, INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public MainViewModel MainVm { get; }
    private AppItem _currentApp = new();
    public AppItem CurrentApp
    {
        get => _currentApp;
        private set
        {
            _currentApp = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentApp)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DeviceSwitchMessage)));
        }
    }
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
            UpdatePrimaryActionState();
            var sha = item.Variants.FirstOrDefault()?.Sha256;
            ChecksumText.Text = string.IsNullOrWhiteSpace(sha) ? "No checksum published" : sha;
            CheckVtBtn.IsEnabled = !string.IsNullOrWhiteSpace(sha);
            SecurityResultText.Text = string.IsNullOrWhiteSpace(sha)
                ? "No published checksum to query. Authenticode will be checked when installing."
                : "Ready for on-demand VirusTotal SHA-256 lookup.";

            var safeShots = ScreenshotCacheService.FilterAllowedUrls(item.Screenshots);
            ScreenshotsFlipView.ItemsSource = safeShots;
            ScreenshotsCard.Visibility = safeShots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            Bindings.Update();
            await LoadReleaseNotesAsync(item);
        }
    }

    private void UpdatePrimaryActionState()
    {
        var state = AppDetailLogic.ResolvePrimaryAction(
            CurrentApp.IsPcApp,
            CurrentApp.Id,
            CurrentApp.Name,
            MainVm.DownloadQueue,
            MainVm.AvailableUpdates,
            MainVm.InstalledApps);
        PrimaryActionBtn.Content = state.Label;
        ReinstallBtn.Visibility = state.CanReinstall ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnScreenshotFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is Image img)
            img.Visibility = Visibility.Collapsed;
    }

    private async void OnCheckVirusTotalClicked(object sender, RoutedEventArgs e)
    {
        var sha = CurrentApp.Variants.FirstOrDefault()?.Sha256;
        if (string.IsNullOrWhiteSpace(sha)) return;

        var vt = ((App)Application.Current).Services.GetService<IVirusTotalService>();
        if (vt == null)
        {
            SecurityResultText.Text = "VirusTotal service unavailable.";
            return;
        }

        CheckVtBtn.IsEnabled = false;
        VtRing.IsActive = true;
        VtRing.Visibility = Visibility.Visible;
        try
        {
            var res = await vt.LookupHashAsync(sha);
            SecurityResultText.Text = res.Summary;
        }
        finally
        {
            CheckVtBtn.IsEnabled = true;
            VtRing.IsActive = false;
            VtRing.Visibility = Visibility.Collapsed;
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
                ReleaseNotesText.Text = ChangelogFormatter.FormatSafe(latest.ReleaseNotes);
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
