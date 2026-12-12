using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OrionStore.ViewModels;

namespace OrionStore.Views;

public sealed partial class SettingsPage : Page
{
    public MainViewModel ViewModel { get; }

    public SettingsPage()
    {
        ViewModel = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
    }

    private void OnThemeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox cb && cb.SelectedItem is string theme)
        {
            ViewModel.ApplyTheme(theme);
        }
    }
}
