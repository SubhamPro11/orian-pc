using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using OrionStore.Services;
using OrionStore.ViewModels;

namespace OrionStore;

public partial class App : Application
{
    private Window? _window;

    public IServiceProvider Services { get; }
    public IntPtr MainWindowHandle => _window != null ? WinRT.Interop.WindowNative.GetWindowHandle(_window) : IntPtr.Zero;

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
        services.AddSingleton<IAuthenticodeService>(_ => new AuthenticodeService());
        services.AddSingleton<IVirusTotalService, VirusTotalService>();
        services.AddSingleton<IDownloadService, DownloadService>();
        services.AddSingleton<IInstallerService>(sp =>
            new InstallerService(
                authenticode: sp.GetRequiredService<IAuthenticodeService>(),
                virusTotal: sp.GetRequiredService<IVirusTotalService>()));
        services.AddSingleton<IInstalledAppsService, InstalledAppsService>();
        services.AddSingleton<IWinGetService, WinGetService>();
        services.AddSingleton<MainViewModel>();
        return services.BuildServiceProvider();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var mainInstance = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey("OrionStoreMain");
            if (!mainInstance.IsCurrent)
            {
                var currentArgs = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
                await mainInstance.RedirectActivationToAsync(currentArgs);
                Environment.Exit(0);
                return;
            }

            mainInstance.Activated += (_, activatedArgs) =>
            {
                if (_window is MainWindow existingMw &&
                    activatedArgs.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launchArgs &&
                    !string.IsNullOrWhiteSpace(launchArgs.Arguments))
                {
                    var forwardedPath = ExtractFilePathFromArgs(launchArgs.Arguments);
                    if (!string.IsNullOrWhiteSpace(forwardedPath))
                    {
                        existingMw.DispatcherQueue.TryEnqueue(() => existingMw.HandleLocalInstallerFile(forwardedPath));
                    }
                }
            };

            var mw = new MainWindow();
            _window = mw;
            _window.Activate();

            var cliPath = Environment.GetCommandLineArgs().Skip(1)
                .FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal) && File.Exists(a));
            if (!string.IsNullOrWhiteSpace(cliPath))
            {
                mw.DispatcherQueue.TryEnqueue(() => mw.HandleLocalInstallerFile(cliPath));
            }
        }
        catch (Exception ex)
        {
            Services.GetService<ILogService>()?.LogError("OnLaunched failed", ex);
            throw;
        }
    }

    private static string? ExtractFilePathFromArgs(string rawArgs)
    {
        var trimmed = rawArgs.Trim().Trim('"');
        return !string.IsNullOrWhiteSpace(trimmed) && File.Exists(trimmed) ? trimmed : null;
    }
}
