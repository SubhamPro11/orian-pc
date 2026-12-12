using CommunityToolkit.Mvvm.ComponentModel;

namespace OrionStore.ViewModels;

public partial class MainViewModel : ObservableObject
{
    [ObservableProperty]
    private string _appTitle = "Orion Store";
}
