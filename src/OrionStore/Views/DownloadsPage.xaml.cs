using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OrionStore.Models;
using OrionStore.ViewModels;

namespace OrionStore.Views;

public sealed partial class DownloadsPage : Page
{
    public MainViewModel ViewModel { get; }

    public DownloadsPage()
    {
        ViewModel = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
    }

    private void OnPauseClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is Guid id) ViewModel.PauseDownload(id);
    }

    private async void OnResumeClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is Guid id) await ViewModel.ResumeDownloadAsync(id);
    }

    private async void OnRetryClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is Guid id) await ViewModel.RetryDownloadAsync(id);
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is Guid id) ViewModel.CancelDownload(id);
    }

    private async void OnInstallClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is DownloadItem item)
        {
            await ViewModel.InstallDownloadedAsync(item, ConfirmDialogAsync);
        }
    }

    private async Task<bool> ConfirmDialogAsync(string title, string message)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = "Install",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }
}
