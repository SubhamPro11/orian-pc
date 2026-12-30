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
        UnhandledException += (_, e) =>
        {
            Services.GetService<ILogService>()?.LogError("Unhandled UI exception", e.Exception);
        };
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogService, FileLogService>();
        services.AddSingleton<Models.DownloadOptions>();
        services.AddSingleton<IDnsOverHttpsService>(sp =>
            new DnsOverHttpsService(log: sp.GetRequiredService<ILogService>()));
        services.AddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<Models.DownloadOptions>();
            var doh = sp.GetRequiredService<IDnsOverHttpsService>();
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(6),
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                ConnectCallback = async (ctx, token) =>
                {
                    var ips = await doh.ResolveAsync(ctx.DnsEndPoint.Host, opts.UseDnsOverHttps, token);
                    var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        await socket.ConnectAsync(ips, ctx.DnsEndPoint.Port, token);
                        return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        });
        services.AddSingleton<ICredentialService, CredentialService>();
        services.AddSingleton<ICatalogSignatureService>(_ => new CatalogSignatureService());
        services.AddSingleton<ICatalogService>(sp =>
            new CatalogService(
                sp.GetRequiredService<HttpClient>(),
                sp.GetRequiredService<ILogService>(),
                signatureService: sp.GetRequiredService<ICatalogSignatureService>()));
        services.AddSingleton<IIconService>(sp =>
            new IconService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ILogService>()));
        services.AddSingleton<IGitHubAuthService, GitHubAuthService>();
        services.AddSingleton<IAdminPublishService, AdminPublishService>();
        services.AddSingleton<ISelfUpdateService, SelfUpdateService>();
        services.AddSingleton<IReleaseService, ReleaseService>();
        services.AddSingleton<IDownloadService, DownloadService>();
        services.AddSingleton<IInstallerService, InstallerService>();
        services.AddSingleton<IInstalledAppsService, InstalledAppsService>();
        services.AddSingleton<IWinGetService, WinGetService>();
        services.AddSingleton<MainViewModel>();
        return services.BuildServiceProvider();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            _window = new MainWindow();
            _window.Activate();
        }
        catch (Exception ex)
        {
            Services.GetService<ILogService>()?.LogError("OnLaunched failed", ex);
            throw;
        }
    }
}
