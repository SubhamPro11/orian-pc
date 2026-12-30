using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OrionStore.Models;
using OrionStore.ViewModels;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace OrionStore.Views;

public sealed partial class OrbitPage : Page
{
    public MainViewModel ViewModel { get; }

    public OrbitPage()
    {
        ViewModel = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
    }

    private async void OnFollowClicked(object sender, RoutedEventArgs e)
    {
        FollowBtn.IsEnabled = false;
        FollowRing.IsActive = true;
        FollowRing.Visibility = Visibility.Visible;
        OrbitStatusText.Text = "Validating and fetching releases...";

        try
        {
            var interval = double.IsNaN(IntervalBox.Value) ? 12 : (int)IntervalBox.Value;
            var (ok, err) = await ViewModel.AddOrbitSourceAsync(
                RepoUrlBox.Text,
                CustomNameBox.Text,
                PreReleaseToggle.IsOn,
                FileFilterBox.Text,
                interval);

            if (!ok)
            {
                OrbitStatusText.Text = err ?? "Could not add repository.";
                return;
            }

            RepoUrlBox.Text = string.Empty;
            CustomNameBox.Text = string.Empty;
            FileFilterBox.Text = string.Empty;
            OrbitStatusText.Text = "Repository followed.";
        }
        finally
        {
            FollowBtn.IsEnabled = true;
            FollowRing.IsActive = false;
            FollowRing.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnCheckOneClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id)
        {
            b.IsEnabled = false;
            try
            {
                await ViewModel.CheckOrbitSourceAsync(id);
            }
            finally
            {
                b.IsEnabled = true;
            }
        }
    }

    private void OnInstallClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is OrbitSource src)
        {
            if (src.SelectedVariant == null && (string.IsNullOrWhiteSpace(src.SelectedDownloadUrl) || src.SelectedDownloadUrl == "#"))
            {
                OrbitStatusText.Text = "No Windows release asset selected. Click Check first or pick another file.";
                return;
            }
            ViewModel.InstallOrbitSource(src);
        }
    }

    private void OnRemoveClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id)
        {
            ViewModel.RemoveOrbitSource(id);
        }
    }

    private void OnAssetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox cb && cb.Tag is string id && cb.SelectedItem is AppVariant variant && e.RemovedItems.Count > 0)
        {
            ViewModel.SelectOrbitPreferredAsset(id, variant.FileName);
        }
    }

    private void OnConfirmRenameClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id)
        {
            ViewModel.ConfirmOrbitRename(id);
        }
    }

    private void OnSaveInstalledVersionClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id && b.Parent is StackPanel panel)
        {
            var box = panel.Children.OfType<TextBox>().FirstOrDefault();
            if (box != null && !string.IsNullOrWhiteSpace(box.Text))
            {
                ViewModel.ConfirmOrbitInstalledVersion(id, box.Text);
                box.Text = string.Empty;
            }
        }
    }

    private async void OnExportClicked(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = "orion-orbit-sources"
        };
        picker.FileTypeChoices.Add("JSON", [".json"]);
        InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);

        var file = await picker.PickSaveFileAsync();
        if (file == null) return;
        await Windows.Storage.FileIO.WriteTextAsync(file, ViewModel.ExportOrbitJson());
        OrbitStatusText.Text = $"Exported Orbit list to {file.Name}.";
    }

    private async void OnImportClicked(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeFilter.Add(".json");
        InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);

        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        var json = await Windows.Storage.FileIO.ReadTextAsync(file);
        var (imported, skipped) = ViewModel.ImportOrbitJson(json);
        OrbitStatusText.Text = $"Imported {imported} source(s), skipped {skipped}.";
    }
}
