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
    private readonly UserSettingsService _userSettings;

    public SettingsPage()
    {
        var services = ((App)Application.Current).Services;
        ViewModel = services.GetRequiredService<MainViewModel>();
        _selfUpdate = services.GetRequiredService<ISelfUpdateService>();
        _doh = services.GetRequiredService<IDnsOverHttpsService>();
        _userSettings = services.GetRequiredService<UserSettingsService>();
        InitializeComponent();
        SelfUpdateStatusText.Text = $"Current version: {_selfUpdate.CurrentStoreVersion}";
    }

    private void OnSettingsSearchChanged(object sender, TextChangedEventArgs e)
    {
        var q = SettingsSearchBox.Text?.Trim() ?? string.Empty;
        foreach (var card in new[] { CardAppearance, CardDownloads, CardUpdates, CardSecurity, CardAccounts, CardAdvanced, CardAbout })
        {
            var tags = card.Tag as string ?? string.Empty;
            card.Visibility = string.IsNullOrEmpty(q) || tags.Contains(q, StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private async void OnExportSettingsClicked(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileSavePicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
            SuggestedFileName = "orion-settings"
        };
        picker.FileTypeChoices.Add("JSON", [".json"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
        var file = await picker.PickSaveFileAsync();
        if (file == null) return;
        await Windows.Storage.FileIO.WriteTextAsync(file, _userSettings.ExportJson());
    }

    private async void OnImportSettingsClicked(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeFilter.Add(".json");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        var json = await Windows.Storage.FileIO.ReadTextAsync(file);
        if (_userSettings.ImportJson(json))
        {
            ViewModel.SelectedTheme = _userSettings.Current.SelectedTheme;
            ViewModel.InstallLocation = _userSettings.Current.InstallLocation;
            ViewModel.DownloadParts = _userSettings.Current.DownloadParts;
            ViewModel.DownloadSpeedLimitKBps = _userSettings.Current.DownloadSpeedLimitKBps;
            ViewModel.UseDnsOverHttps = _userSettings.Current.UseDnsOverHttps;
        }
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

    private void OnViewGplLicenseClicked(object sender, RoutedEventArgs e)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "LICENSE.txt");
        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
    }

    private void OnViewLicensesClicked(object sender, RoutedEventArgs e)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "THIRD_PARTY_LICENSES.md");
        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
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
