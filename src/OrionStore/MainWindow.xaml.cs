using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using OrionStore.ViewModels;

namespace OrionStore;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }

    public MainWindow()
    {
        ViewModel = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
    }
}
