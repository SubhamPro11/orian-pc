using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OrionStore.Models;
using OrionStore.Services;
using OrionStore.ViewModels;

namespace OrionStore.Views;

public sealed partial class BrowsePage : Page
{
    public MainViewModel ViewModel { get; }

    public BrowsePage()
    {
        ViewModel = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
        UpdatePlatformTabStyles();
    }

    private void OnPlatformTabClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            ViewModel.SelectedPlatform = CatalogParser.ParsePlatform(tag);
            UpdatePlatformTabStyles();
        }
    }

    private void UpdatePlatformTabStyles()
    {
        var accent = Application.Current.Resources["AccentButtonStyle"] as Style;
        var def = Application.Current.Resources["DefaultButtonStyle"] as Style;
        PcTabBtn.Style = ViewModel.SelectedPlatform == PlatformType.PC ? accent : def;
        AndroidTabBtn.Style = ViewModel.SelectedPlatform == PlatformType.Android ? accent : def;
        TvTabBtn.Style = ViewModel.SelectedPlatform == PlatformType.TV ? accent : def;
    }

    private void OnAppClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AppItem app)
        {
            ViewModel.OpenAppDetail(app);
        }
    }
}
