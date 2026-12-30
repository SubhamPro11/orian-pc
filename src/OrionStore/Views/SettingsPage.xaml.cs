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
    private readonly IIgnoredUpdatesService _ignored;
    private readonly IOrbitService _orbit;
    private BackupUndoSnapshot? _lastBackupUndo;

    public SettingsPage()
    {
        var services = ((App)Application.Current).Services;
        ViewModel = services.GetRequiredService<MainViewModel>();
        _selfUpdate = services.GetRequiredService<ISelfUpdateService>();
        _doh = services.GetRequiredService<IDnsOverHttpsService>();
        _userSettings = services.GetRequiredService<UserSettingsService>();
        _ignored = services.GetRequiredService<IIgnoredUpdatesService>();
        _orbit = services.GetRequiredService<IOrbitService>();
        InitializeComponent();
        SelfUpdateStatusText.Text = $"Current version: {_selfUpdate.CurrentStoreVersion}";
        PaletteBox.ItemsSource = ThemePaletteService.BuiltInPalettes;
        var savedIdx = Array.FindIndex(ThemePaletteService.BuiltInPalettes, p => p.Hex.Equals(_userSettings.Current.AccentHex, StringComparison.OrdinalIgnoreCase));
        PaletteBox.SelectedIndex = savedIdx >= 0 ? savedIdx : 0;
        CustomAccentBox.Text = _userSettings.Current.AccentHex;
        RefreshWrappedUi();
    }

    private void RefreshWrappedUi()
    {
        var w = ViewModel.GetMonthlyWrappedSummary();
        WrappedSummaryText.Text = $"Month {w.MonthKey}: {w.TotalInstalls} install(s), {w.TotalUpdates} update(s) · Top app: {w.TopAppName} · Top source: {w.TopSource}";
    }

    private void OnResetWrappedClicked(object sender, RoutedEventArgs e)
    {
        ViewModel.ResetWrappedStats();
        RefreshWrappedUi();
    }

    private void OnPalettePresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PaletteBox.SelectedItem is AccentPalette pal)
        {
            CustomAccentBox.Text = pal.Hex;
            var (ok, err) = ViewModel.TryApplyAccentHex(pal.Hex);
            if (ok)
            {
                var cur = _userSettings.Current;
                cur.AccentHex = pal.Hex;
                _userSettings.Save(cur);
            }
            PaletteStatusText.Text = ok ? $"✓ Selected: {pal.Name} ({pal.Hex})" : (err ?? string.Empty);
        }
    }

    private void OnApplyCustomAccentClicked(object sender, RoutedEventArgs e)
    {
        var hex = CustomAccentBox.Text?.Trim() ?? string.Empty;
        var (ok, err) = ViewModel.TryApplyAccentHex(hex);
        if (ok)
        {
            var cur = _userSettings.Current;
            cur.AccentHex = hex;
            _userSettings.Save(cur);
        }
        PaletteStatusText.Text = ok ? $"✓ Selected: Custom ({hex})" : (err ?? "Invalid accent.");
    }

    private async void OnExportFullBackupClicked(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileSavePicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
            SuggestedFileName = "orion-full-backup"
        };
        picker.FileTypeChoices.Add("JSON", [".json"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
        var file = await picker.PickSaveFileAsync();
        if (file == null) return;
        await Windows.Storage.FileIO.WriteTextAsync(file, LocalBackupService.ExportJson(_userSettings, _ignored, _orbit));
        BackupStatusText.Text = $"Exported backup to {file.Name}.";
    }

    private async void OnImportFullBackupClicked(object sender, RoutedEventArgs e)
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
        var (valid, preview, _) = LocalBackupService.PreviewBackup(json);
        if (!valid)
        {
            BackupStatusText.Text = preview;
            return;
        }

        var dlg = new ContentDialog
        {
            Title = "Import Backup?",
            Content = $"{preview}\n\nBackground updates remain disabled until you turn them on. Undo is available for this session only (not kept after restart). Proceed?",
            PrimaryButtonText = "Import",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var (ok, summary, undo) = LocalBackupService.ImportJson(json, _userSettings, _ignored, _orbit);
        if (ok && undo != null)
        {
            _lastBackupUndo = undo;
            UndoBackupBtn.Visibility = Visibility.Visible;
        }
        ViewModel.RefreshIgnoredUpdatesList();
        ViewModel.RefreshOrbitSourcesList();
        BackupStatusText.Text = summary;
    }

    private void OnUndoBackupClicked(object sender, RoutedEventArgs e)
    {
        if (_lastBackupUndo == null) return;
        LocalBackupService.UndoImport(_lastBackupUndo, _userSettings, _ignored, _orbit);
        _lastBackupUndo = null;
        UndoBackupBtn.Visibility = Visibility.Collapsed;
        ViewModel.RefreshIgnoredUpdatesList();
        ViewModel.RefreshOrbitSourcesList();
        BackupStatusText.Text = "Restored previous state before import.";
    }

    private void OnSettingsSearchChanged(object sender, TextChangedEventArgs e)
    {
        var q = SettingsSearchBox.Text?.Trim() ?? string.Empty;
        foreach (var card in new[] { CardAppearance, CardDownloads, CardUpdates, CardSecurity, CardAccounts, CardAdvanced, CardWrappedBackup, CardAbout })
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
