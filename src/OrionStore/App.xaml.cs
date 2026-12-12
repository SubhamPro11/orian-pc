using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using OrionStore.Services;
using OrionStore.ViewModels;

namespace OrionStore;

public partial class App : Application
{
    private Window? _window;

    public IServiceProvider Services { get; }

    public App()
    {
        InitializeComponent();
        Services = ConfigureServices();
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromSeconds(15) });
        services.AddSingleton<ICredentialService, CredentialService>();
        services.AddSingleton<ICatalogService, CatalogService>();
        services.AddSingleton<IReleaseService, ReleaseService>();
        services.AddSingleton<IDownloadService, DownloadService>();
        services.AddSingleton<IInstallerService, InstallerService>();
        services.AddSingleton<IInstalledAppsService, InstalledAppsService>();
        services.AddSingleton<MainViewModel>();
        return services.BuildServiceProvider();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
