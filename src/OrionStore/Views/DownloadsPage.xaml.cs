using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OrionStore.Models;
using OrionStore.ViewModels;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace OrionStore.Views;

public sealed partial class DownloadsPage : Page
{
    public MainViewModel ViewModel { get; }

    public DownloadsPage()
    {
        ViewModel = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
    }

    private async void OnPickLocalFileClicked(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".exe");
        picker.FileTypeFilter.Add(".msi");
        picker.FileTypeFilter.Add(".msix");
        picker.FileTypeFilter.Add(".msixbundle");
        picker.FileTypeFilter.Add(".zip");

        if (Application.Current is App app && app.MainWindowHandle != IntPtr.Zero)
        {
            InitializeWithWindow.Initialize(picker, app.MainWindowHandle);
        }

        var file = await picker.PickSingleFileAsync();
        if (file != null)
        {
            await ViewModel.InstallLocalFileAsync(file.Path, ConfirmDialogAsync);
        }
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

    private async void OnOpenFolderClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string path && !string.IsNullOrWhiteSpace(path))
        {
            var dir = Path.GetDirectoryName(path);
            if (File.Exists(path))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                return;
            }
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                return;
            }

            await new ContentDialog
            {
                Title = "File not found",
                Content = "The downloaded file and its folder are no longer on disk.",
                CloseButtonText = "OK",
                XamlRoot = this.XamlRoot
            }.ShowAsync();
        }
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
