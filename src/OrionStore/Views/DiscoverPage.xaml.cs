using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OrionStore.Models;
using OrionStore.ViewModels;

namespace OrionStore.Views;

public sealed partial class DiscoverPage : Page
{
    public MainViewModel ViewModel { get; }

    public DiscoverPage()
    {
        ViewModel = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
    }

    private void OnFeaturedInspectClicked(object sender, RoutedEventArgs e)
    {
        if (ViewModel.FeaturedApp != null)
        {
            ViewModel.OpenAppDetail(ViewModel.FeaturedApp);
        }
    }

    private void OnAppClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AppItem app)
        {
            ViewModel.OpenAppDetail(app);
        }
    }

    private void OnCategoryButtonClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string category)
        {
            ViewModel.BrowseCategory(category);
        }
    }

    private void OnOpenUpdatesClicked(object sender, RoutedEventArgs e)
    {
        ViewModel.NavigateTo("Updates");
    }
}
