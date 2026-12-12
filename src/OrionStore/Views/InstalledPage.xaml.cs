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

    private async void OnBatchUninstallClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.BatchUninstallSelectedAsync(ConfirmDialogAsync);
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
