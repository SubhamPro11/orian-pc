using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OrionStore.Services;
using OrionStore.ViewModels;

namespace OrionStore.Views;

public sealed partial class SettingsPage : Page
{
    public MainViewModel ViewModel { get; }
    private readonly ISelfUpdateService _selfUpdate;
    private readonly IDnsOverHttpsService _doh;

    public SettingsPage()
    {
        var services = ((App)Application.Current).Services;
        ViewModel = services.GetRequiredService<MainViewModel>();
        _selfUpdate = services.GetRequiredService<ISelfUpdateService>();
        _doh = services.GetRequiredService<IDnsOverHttpsService>();
        InitializeComponent();
        SelfUpdateStatusText.Text = $"Current version: {_selfUpdate.CurrentStoreVersion}";
    }

    private async void OnTestConnectionClicked(object sender, RoutedEventArgs e)
    {
        ConnectionTestBtn.IsEnabled = false;
        ConnectionTestRing.IsActive = true;
        ConnectionTestRing.Visibility = Visibility.Visible;
        ConnectionTestSummary.Text = "Testing DNS and catalog mirrors...";
        ConnectionTestDetails.Visibility = Visibility.Collapsed;

        try
        {
            var res = await _doh.RunConnectionTestAsync();
            ConnectionTestSummary.Text = res.Summary;
            ConnectionTestDetails.Text = res.Details;
            ConnectionTestDetails.Visibility = Visibility.Visible;
        }
        finally
        {
            ConnectionTestBtn.IsEnabled = true;
            ConnectionTestRing.IsActive = false;
            ConnectionTestRing.Visibility = Visibility.Collapsed;
        }
    }

    private void OnThemeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox cb && cb.SelectedItem is string theme)
        {
            ViewModel.ApplyTheme(theme);
        }
    }

    private void OnUnignoreClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string appId)
        {
            ViewModel.UnignoreUpdate(appId);
        }
    }

    private async void OnCheckStoreUpdateClicked(object sender, RoutedEventArgs e)
    {
        SelfUpdateStatusText.Text = "Checking GitHub Releases...";
        var info = await _selfUpdate.CheckForStoreUpdateAsync();

        if (!string.IsNullOrWhiteSpace(info.ErrorMessage))
        {
            SelfUpdateStatusText.Text = info.ErrorMessage;
            return;
        }

        if (!info.Available)
        {
            SelfUpdateStatusText.Text = $"Up to date ({_selfUpdate.CurrentStoreVersion})";
            return;
        }

        if (!info.IsChecksumVerified)
        {
            SelfUpdateStatusText.Text = $"Update {info.Version} found, but lacks a valid signed checksum.";
            return;
        }

        SelfUpdateStatusText.Text = $"Update available: {info.Version}";

        var dlg = new ContentDialog
        {
            Title = $"Install Orion Store {info.Version}?",
            Content = $"Package: {info.AssetName}\nVerified SHA-256: {info.ExpectedSha256}\n\nDo you want to download and run the installer?",
            PrimaryButtonText = "Download & Install",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        SelfUpdateStatusText.Text = "Downloading and verifying checksum...";
        var (ok, localPath, err) = await _selfUpdate.DownloadAndVerifyUpdateAsync(info);
        if (!ok || string.IsNullOrWhiteSpace(localPath))
        {
            SelfUpdateStatusText.Text = err ?? "Verification failed.";
            return;
        }

        SelfUpdateStatusText.Text = $"Verified. Launching {info.AssetName}...";
        Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
    }
}
