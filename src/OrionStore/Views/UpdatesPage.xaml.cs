using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OrionStore.Models;
using OrionStore.Services;
using OrionStore.ViewModels;

namespace OrionStore.Views;

public sealed partial class UpdatesPage : Page
{
    public MainViewModel ViewModel { get; }

    public UpdatesPage()
    {
        ViewModel = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
    }

    private async void OnUpdateOneClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is UpdateItem upd)
        {
            await RunUpdateAsync(upd);
        }
    }

    private void OnIgnoreOneClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is UpdateItem upd)
        {
            ViewModel.IgnoreUpdate(upd);
        }
    }

    private async void OnUpdateAllClicked(object sender, RoutedEventArgs e)
    {
        foreach (var upd in ViewModel.AvailableUpdates.ToList())
        {
            await RunUpdateAsync(upd);
        }
    }

    private async Task RunUpdateAsync(UpdateItem upd)
    {
        if (upd.CatalogApp.SourceProvider == SourceProvider.WinGet && !string.IsNullOrWhiteSpace(upd.CatalogApp.WinGetId))
        {
            await ViewModel.StartWinGetUpgradeAsync(upd, ConfirmDialogAsync);
            return;
        }

        var variant = upd.CatalogApp.Variants.FirstOrDefault() ?? new AppVariant
        {
            Arch = "x64",
            Url = upd.CatalogApp.DownloadUrl,
            FileName = Path.GetFileName(upd.CatalogApp.DownloadUrl.Split('?')[0]),
            PackageType = CatalogParser.DeterminePackageType(upd.CatalogApp.DownloadUrl)
        };
        await ViewModel.StartDownloadAndInstallAsync(upd.CatalogApp, variant, ConfirmDialogAsync);
    }

    private async Task<bool> ConfirmDialogAsync(string title, string message)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = "Update",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }
}
