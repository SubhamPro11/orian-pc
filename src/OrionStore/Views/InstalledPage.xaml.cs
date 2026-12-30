using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OrionStore.ViewModels;

namespace OrionStore.Views;

public sealed partial class InstalledPage : Page
{
    public MainViewModel ViewModel { get; }

    public InstalledPage()
    {
        ViewModel = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
    }

    private void OnItemSelectionChanged(object sender, RoutedEventArgs e)
    {
        ViewModel.NotifyInstalledSelectionChanged();
    }

    private Models.AppItem? _lastUninstalledCatalogApp;

    private async void OnBatchUninstallClicked(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel.InstalledApps.Where(a => a.IsSelected == true).ToList();
        if (selected.Count == 0) return;

        var matched = ViewModel.FindCatalogMatchesForTest(selected).FirstOrDefault();
        await ViewModel.BatchUninstallSelectedAsync(ConfirmDialogAsync);

        _lastUninstalledCatalogApp = matched;
        if (matched != null)
        {
            UninstallUndoBar.Message = $"Uninstalled {selected.Count} app(s). You can reinstall '{matched.Name}' from the catalog.";
            UndoReinstallBtn.Visibility = Visibility.Visible;
        }
        else
        {
            UninstallUndoBar.Message = $"Uninstalled {selected.Count} app(s). Note: non-catalog Registry/MSIX apps cannot be automatically reinstalled.";
            UndoReinstallBtn.Visibility = Visibility.Collapsed;
        }
        UninstallUndoBar.IsOpen = true;
    }

    private void OnUndoReinstallClicked(object sender, RoutedEventArgs e)
    {
        if (_lastUninstalledCatalogApp != null)
        {
            UninstallUndoBar.IsOpen = false;
            ViewModel.OpenAppDetail(_lastUninstalledCatalogApp);
        }
    }

    private async Task<bool> ConfirmDialogAsync(string title, string message)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = "Uninstall",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }
}
