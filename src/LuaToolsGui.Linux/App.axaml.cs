using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using LuaToolsGui.Services;
using Res = LuaToolsGui.Resources.Strings;
using LuaToolsGui.Services.AppInfo;
using LuaToolsGui.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LuaToolsGui;

public partial class App : Application
{
    private static IHost _host = null!;

    internal static IServiceProvider Services { get; private set; } = null!;

    /// <summary>Set at startup so the loopback /check-updates route can run the same update flow.</summary>
    internal static Func<Task>? RunUpdateFlow;

    private static MainWindow? _window;

    /// <summary>Loading window shown from the first dispatcher turn until the main window is up.</summary>
    private Views.SplashWindow? _splash;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        // The splash goes up before any service, host or window work: those can block the UI thread
        // for seconds (first-run font/config scans, D-Bus tray, xdg helpers), and a menu launch with
        // no window on screen looks like nothing happened.
        if (!Program.StartMinimized)
        {
            _splash = new Views.SplashWindow();
            _splash.Show();
            // Background priority lets the splash be laid out and painted before the setup below.
            Dispatcher.UIThread.Post(() => StartDesktop(desktop), DispatcherPriority.Background);
        }
        else
        {
            StartDesktop(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static readonly System.Diagnostics.Stopwatch StartupClock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>
    /// Records a startup phase in ~/.config/LuaToolsGui/startup.log (and on stdout with
    /// LUATOOLS_STARTUP_TRACE=1), so a menu launch that never shows a window can be diagnosed.
    /// </summary>
    private static void TraceStartup(string phase)
    {
        string line = $"{phase}: {StartupClock.ElapsedMilliseconds} ms";
        StartupLog.Write(line);
        if (Environment.GetEnvironmentVariable("LUATOOLS_STARTUP_TRACE") == "1")
            Console.WriteLine($"[startup] {line}");
    }

    private void StartDesktop(IClassicDesktopStyleApplicationLifetime desktop)
    {
        TraceStartup("setup begin");
        _host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<SettingsService>();
                services.AddSingleton<CacheService>();
                services.AddSingleton<SteamService>();
                services.AddSingleton<SteamAppListCache>();
                services.AddSingleton<SteamAppInfoCache>();
                services.AddSingleton<CoverCache>();
                services.AddSingleton<ToastService>();
                services.AddSingleton<SteamDepotInfo>();
                services.AddSingleton<LuaVault>();
                services.AddSingleton<LaunchModStore>();
                services.AddSingleton<LaunchOptionsService>();
                services.AddSingleton<LuaInstaller>();
                services.AddSingleton<SteamLibraryService>();
                services.AddSingleton<DonateKeysService>();
                services.AddSingleton<AnalyticsService>();
                services.AddSingleton<GithubProxy>();
                services.AddSingleton<HardwareAppIdService>();
                services.AddSingleton<SteamlessService>();
                services.AddSingleton<SteamAutoCrackService>();
                services.AddSingleton<CloudRedirectService>();
                services.AddSingleton<DepotDownloaderService>();
                services.AddSingleton<DepotCacheMigrationService>();
                services.AddSingleton<AppliedFixIndexService>();
                services.AddSingleton<UnlockerService>();
                services.AddSingleton<PluginInstallerService>();
                // Linux install path: depots go straight into the Steam library and an appmanifest is
                // written, because Steam itself has no license for these apps.
                services.AddSingleton<GameInstallService>();
                // License injection on Linux goes through SLSsteam's config (the LD_AUDIT loader).
                services.AddSingleton<SlsSteamService>();
                // Depot keys in Steam's own config.vdf, so Steam's downloads/repairs can decrypt.
                services.AddSingleton<SteamConfigVdfService>();
                // The moon loader persists appinfo with an atomic swap, which an encrypted $HOME refuses —
                // without it Steam has an ownership ticket but no library entry. Self-heals the cache path.
                services.AddSingleton<AppInfoCacheRepairService>();
                services.AddHostedService(sp => sp.GetRequiredService<AppInfoCacheRepairService>());
                // Per-game offline mode: a compat tool that runs Proton in a network namespace.
                services.AddSingleton<OfflineModeService>();
                // Licences every lua on disk, not just the ones added through the store-page route.
                services.AddHostedService<LuaLicenseService>();
                // And mounts them: licence, download, appmanifest, keys — every lua, no manual step.
                services.AddHostedService<LuaMountService>();
                services.AddTransient<DropInstallViewModel>(); // one per page (Home, Add)
                services.AddSingleton<AuthService>();
                services.AddSingleton<LuaToolsApiClient>();
                services.AddSingleton<HubcapService>();
                services.AddSingleton<UpdateService>();
                services.AddSingleton<LuaToolsGui.Services.Downloads.DownloadQueue>();
                services.AddHostedService(sp => sp.GetRequiredService<LuaToolsGui.Services.Downloads.DownloadQueue>());
                services.AddSingleton<LuaToolsGui.Services.Downloads.ManifestJobFactory>();
                services.AddSingleton<PluginAddService>();
                services.AddSingleton<HttpServerService>();
                services.AddHostedService(sp => sp.GetRequiredService<HttpServerService>());
                // The injector is platform-neutral (CDP over 127.0.0.1:8080); only the Windows loader DLL
                // and its junction were Windows-specific. Hosted here so the store-page plugin's JS is
                // injected into Steam's store tabs on Linux too.
                services.AddSingleton<CefInjectorService>();
                services.AddHostedService(sp => sp.GetRequiredService<CefInjectorService>());
                services.AddSingleton<DownloadViewModel>();
                services.AddSingleton<SettingsViewModel>();
                services.AddSingleton<ManageViewModel>();
                services.AddSingleton<BuildsViewModel>();
                services.AddTransient<LaunchOptionsViewModel>();
                services.AddSingleton<HomeViewModel>();
                services.AddSingleton<ModeViewModel>();
                services.AddSingleton<FixesViewModel>();
                services.AddSingleton<DownloadsViewModel>();
                services.AddSingleton<PluginViewModel>();
                services.AddSingleton<OnboardingViewModel>();
                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();

        Services = _host.Services;

        var dns = Services.GetRequiredService<SettingsService>();
        AppHttp.ModeProvider = () => dns.DnsMode;

        _ = Task.Run(() =>
        {
            try
            {
                string legacy = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LuaTools");
                if (Directory.Exists(legacy)) Directory.Delete(legacy, recursive: true);
            }
            catch { /* best effort, never block startup on cleanup */ }

            LuaToolsGui.Services.Downloads.HttpFileDownloader.SweepStale();
        });

        _host.Start();
        TraceStartup("host started");

        // Every Steam launch this app performs re-writes the lua depot keys into config.vdf: Steam only
        // reads that file at start, and drops unknown edits when it rewrites on exit. Restart paths stop
        // Steam first, so the keys land while nothing else can overwrite them.
        SteamService.StartingSteam = () =>
        {
            // Every restart path stops Steam first, which is the only safe moment to move its appcache.
            try { Services.GetRequiredService<AppInfoCacheRepairService>().TryRepair(); }
            catch { /* repair is best effort; a launch must never depend on it */ }

            try { Services.GetRequiredService<SteamConfigVdfService>().WriteKeysForInstalledLuas(); }
            catch { /* a missing/broken config.vdf must never block Steam from starting */ }
        };

        if (ModeMigration.Apply(Services.GetRequiredService<SettingsService>()))
            Services.GetRequiredService<CacheService>().OnboardingComplete = false;

        Services.GetRequiredService<UnlockerService>().EnsureLuaPathRegistered();


        var main = Services.GetRequiredService<MainViewModel>();
        var settingsVm = Services.GetRequiredService<SettingsViewModel>();
        var download = Services.GetRequiredService<DownloadViewModel>();
        var manage = Services.GetRequiredService<ManageViewModel>();
        var builds = Services.GetRequiredService<BuildsViewModel>();
        var home = Services.GetRequiredService<HomeViewModel>();
        var toast = Services.GetRequiredService<ToastService>();

        var window = Services.GetRequiredService<MainWindow>();
        _window = window;
        desktop.MainWindow = window;
        TraceStartup("main window built");

        settingsVm.RequestRestart = () => UpdateService.Relaunch();
        settingsVm.RequestShowWindow = () => window.RestoreFromTray();
        settingsVm.RequestSignIn = () => main.SignInCommand.ExecuteAsync(null);
        settingsVm.RequestRestartPrompt = () => toast.ShowAction(
            Res.Lang_Changed_Title,
            Res.Lang_Changed_Body,
            Res.Lang_Changed_Restart,
            () => settingsVm.RequestRestart?.Invoke());

        manage.NavigateToAdd = appId => { window.NavigateToAdd(); download.SeedSearch(appId); };
        manage.NavigateToBuilds = appId => { window.NavigateToBuilds(); _ = builds.SelectAppAsync(appId); };
        manage.OpenLaunchOptions = (appId, name) => window.OpenLaunchOptions(appId, name);

        builds.NavigateToManage = appId => { window.NavigateToManage(); _ = manage.OpenDetailForAppIdAsync(appId); };
        builds.RequestShowDownloads = window.NavigateToDownloads;

        home.NavigateToGame = appId => { window.NavigateToManage(); _ = manage.OpenDetailForAppIdAsync(appId); };
        home.NavigateToPlugin = window.NavigateToPlugin;
        home.NavigateToManage = window.NavigateToManage;
        home.NavigateToSettings = window.NavigateToSettings;
        home.NavigateToMode = window.NavigateToMode;

        download.NavigateToGame = appId => { window.NavigateToManage(); _ = manage.OpenDetailForAppIdAsync(appId); };
        Services.GetRequiredService<DownloadsViewModel>().RevealItem = _ => window.NavigateToAdd();
        main.Onboarding.RefreshHome = () => _ = home.LoadAsync();

        Func<Task> navigateToSignIn = () =>
        {
            settingsVm.LoginRequiredMessage = Res.Settings_LoginRequired;
            window.NavigateToSettings();
            return Task.CompletedTask;
        };
        download.RequestSignIn = navigateToSignIn;
        Services.GetRequiredService<FixesViewModel>().RequestSignIn = navigateToSignIn;

        Func<long, Task> installByAppId = appId =>
        {
            window.HandleProtocolUrl($"luatools://install/{appId}");
            return Task.CompletedTask;
        };
        home.Drop.InstallByAppId = installByAppId;
        download.Drop.InstallByAppId = installByAppId;

        var installer = Services.GetRequiredService<LuaInstaller>();
        var appInfo = Services.GetRequiredService<SteamAppInfoCache>();
        async Task RefreshInstalledAsync(long appId)
        {
            _ = manage.LoadAsync();
            _ = builds.LoadAsync();
            await home.RefreshLibraryAsync();
            if (await appInfo.EnsureFullDetailsAsync(appId))
                await home.RefreshLibraryAsync();
        }
        // Fires from whichever thread finished the install (plugin backend included) → marshal to UI.
        installer.Installed += appId => Platform.Post(() => _ = RefreshInstalledAsync(appId));

        RunUpdateFlow = () => Services.GetRequiredService<UpdateService>().CheckAndStageAsync();
        _ = window.StartAsync();
        if (!Program.StartMinimized)
        {
            // Close the splash only once the real window has had its render pass, so there is no
            // flash of empty desktop between the two.
            window.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                _splash?.Close();
                _splash = null;
            }, DispatcherPriority.Background);

            window.Show();
        }

        TraceStartup("window shown");

        // Desktop integration spawns xdg helpers (menu entry, icon cache, luatools:// handler). It runs
        // off the UI thread and after the window is on screen, so none of it delays the launch.
        _ = Task.Run(() =>
        {
            try { DesktopEntryService.EnsureRegistered(); } catch { /* best effort */ }
            try { ProtocolService.Register(); } catch { /* best effort */ }
        });

        _ = Services.GetRequiredService<DonateKeysService>().SendPendingKeysIfEnabledAsync();
        _ = Services.GetRequiredService<AnalyticsService>().TrackAppLaunchAsync();
        _ = Services.GetRequiredService<HardwareAppIdService>().EnsureFreshAsync();
        _ = Services.GetRequiredService<DepotCacheMigrationService>().RunAsync();

        // Never block the UI thread on host shutdown: hosted services (the download queue) marshal back
        // to it, so `StopAsync().GetAwaiter().GetResult()` deadlocked every close.
        desktop.ShutdownRequested += (_, _) => _ = ShutDownHostAsync();
    }

    private static bool _hostStopped;

    /// <summary>
    /// Stops the host and releases the single-instance socket. Bounded to 3 s so a stuck download can
    /// never hold the window or the process open, and safe to call more than once.
    /// </summary>
    internal static async Task ShutDownHostAsync()
    {
        if (_hostStopped) return;
        _hostStopped = true;

        StartupLog.Write("shutdown: stopping host");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _host.StopAsync(cts.Token).ConfigureAwait(false);
        }
        catch { /* a stuck download must not hold the exit */ }

        try { _host.Dispose(); } catch { /* already disposed */ }
        SingleInstance.Stop();
        StartupLog.Write("shutdown: done");
    }

    /// <summary>A second launch poked the socket: surface the window and run any URL it left behind.</summary>
    internal static void RestoreMainWindow()
    {
        _window?.RestoreFromTray();
        if (ProtocolService.TryReadPending() is { } url) _window?.HandleProtocolUrl(url);
    }
}
