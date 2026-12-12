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
        services.AddSingleton<ILogService, FileLogService>();
        services.AddSingleton(_ =>
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(8),
                AutomaticDecompression = System.Net.DecompressionMethods.All
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        });
        services.AddSingleton<ICredentialService, CredentialService>();
        services.AddSingleton<ICatalogService>(sp =>
            new CatalogService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ILogService>()));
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
