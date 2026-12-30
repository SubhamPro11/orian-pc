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
        PerfDiagnostics.Initialize();
        using var perfScope = PerfDiagnostics.Scope("App.ctor");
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
        services.AddSingleton<UserSettingsService>();
        services.AddSingleton<WrappedStatsService>();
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
        services.AddSingleton<IIgnoredUpdatesService>(_ => new IgnoredUpdatesService());
        services.AddSingleton<IBackgroundTaskService>(sp =>
            new BackgroundTaskService(log: sp.GetRequiredService<ILogService>()));
        services.AddSingleton<IOrbitService>(sp =>
            new OrbitService(sp.GetRequiredService<IReleaseService>(), log: sp.GetRequiredService<ILogService>()));
        services.AddSingleton<IOrionAiService>(sp =>
            new OrionAiService(null, sp.GetRequiredService<ICredentialService>(), log: sp.GetRequiredService<ILogService>()));
        services.AddSingleton<IWinGetService, WinGetService>();
        services.AddSingleton<MainViewModel>();
        return services.BuildServiceProvider();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var cliArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
            if (cliArgs.Any(a => a.Equals("--background-check", StringComparison.OrdinalIgnoreCase)))
            {
                await RunHeadlessBackgroundCheckAsync();
                Environment.Exit(0);
                return;
            }

            try
            {
                var mgr = Microsoft.Windows.AppNotifications.AppNotificationManager.Default;
                mgr.NotificationInvoked += (_, toastArgs) =>
                {
                    if (_window is MainWindow existingMw)
                    {
                        existingMw.DispatcherQueue.TryEnqueue(() => existingMw.OpenUpdatesFromNotification());
                    }
                };
                mgr.Register();
            }
            catch
            {
                // Ignore if notification registration unavailable
            }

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
                if (_window is MainWindow existingMw)
                {
                    if (activatedArgs.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.AppNotification)
                    {
                        existingMw.DispatcherQueue.TryEnqueue(() => existingMw.OpenUpdatesFromNotification());
                        return;
                    }

                    if (activatedArgs.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launchArgs &&
                        !string.IsNullOrWhiteSpace(launchArgs.Arguments))
                    {
                        var forwardedPath = ExtractFilePathFromArgs(launchArgs.Arguments);
                        if (!string.IsNullOrWhiteSpace(forwardedPath))
                        {
                            existingMw.DispatcherQueue.TryEnqueue(() => existingMw.HandleLocalInstallerFile(forwardedPath));
                        }
                    }
                }
            };

            var mw = new MainWindow();
            _window = mw;
            _window.Activate();

            _ = Services.GetRequiredService<IBackgroundTaskService>().EnsurePathUpToDateOnStartupAsync();

            if (!string.IsNullOrWhiteSpace(args.Arguments) &&
                args.Arguments.Contains("open-updates", StringComparison.OrdinalIgnoreCase))
            {
                mw.DispatcherQueue.TryEnqueue(() => mw.OpenUpdatesFromNotification());
            }

            var cliPath = cliArgs.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal) && File.Exists(a));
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

    private async Task RunHeadlessBackgroundCheckAsync()
    {
        try
        {
            var bg = Services.GetRequiredService<IBackgroundTaskService>();
            var cat = Services.GetRequiredService<ICatalogService>();
            var inst = Services.GetRequiredService<IInstalledAppsService>();
            var ign = Services.GetRequiredService<IIgnoredUpdatesService>();
            var rel = Services.GetRequiredService<IReleaseService>();
            var cred = Services.GetRequiredService<ICredentialService>();
            var http = Services.GetRequiredService<HttpClient>();
            var orbit = Services.GetService<IOrbitService>();

            await bg.RunBackgroundCheckAsync(cat, inst, ign, rel, cred, http, count =>
            {
                try
                {
                    var mgr = Microsoft.Windows.AppNotifications.AppNotificationManager.Default;
                    mgr.Register();
                    var xml = $"<toast launch=\"action=open-updates\"><visual><binding template=\"ToastGeneric\"><text>Orion Store</text><text>{count} update(s) available</text></binding></visual></toast>";
                    mgr.Show(new Microsoft.Windows.AppNotifications.AppNotification(xml));
                }
                catch
                {
                    // Ignore toast errors in headless mode
                }
            }, orbitService: orbit);
        }
        catch (Exception ex)
        {
            Services.GetService<ILogService>()?.LogError("Headless background check failed", ex);
        }
    }

    private static string? ExtractFilePathFromArgs(string rawArgs)
    {
        var trimmed = rawArgs.Trim().Trim('"');
        return !string.IsNullOrWhiteSpace(trimmed) && File.Exists(trimmed) ? trimmed : null;
    }
}
