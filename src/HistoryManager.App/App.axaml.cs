using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using HistoryManager.App.Services;
using HistoryManager.App.ViewModels;
using HistoryManager.App.Views;
using HistoryManager.Collectors;
using HistoryManager.Core.Interfaces;
using HistoryManager.Infrastructure.Export;
using HistoryManager.Infrastructure.MySql;
using HistoryManager.Infrastructure.Queue;
using HistoryManager.Infrastructure.Settings;
using HistoryManager.Infrastructure.Storage;
using HistoryManager.Infrastructure.Sync;
using HistoryManager.Infrastructure.Turso;
using HistoryManager.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HistoryManager.App;

public partial class App : Application
{
    public IServiceProvider? Services { get; private set; }
    private MainWindow? _mainWindow;
    private MainWindowViewModel? _mainViewModel;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var services = new ServiceCollection();
        ConfigureServices(services);
        Services = services.BuildServiceProvider();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

            var vm = Services.GetRequiredService<MainWindowViewModel>();
            var mainWindow = new MainWindow(vm);
            _mainViewModel = vm;
            _mainWindow = mainWindow;
            RestoreWindowBounds(mainWindow, Services.GetRequiredService<IConnectionSettingsStore>());
            ApplyAppIcon(mainWindow);
            desktop.MainWindow = mainWindow;

            // A replacement process may start behind the app that received focus on exit.
            // Activate once after native window creation, independent of database loading.
            mainWindow.Opened += ActivateOnFirstOpen;
            void ActivateOnFirstOpen(object? sender, EventArgs e)
            {
                mainWindow.Opened -= ActivateOnFirstOpen;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!mainWindow.IsVisible || mainWindow.IsActive) return;
                    if (OperatingSystem.IsMacOS())
                        MacDockIconHelper.TrySetDockVisibility(true);
                    mainWindow.BringToFront();
                }, Avalonia.Threading.DispatcherPriority.Loaded);
            }

            if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
            {
                activatable.Activated += (_, _) =>
                {
                    ShowMainWindow(desktop, mainWindow);
                    _ = vm.EnsureBackgroundAgentAsync();
                };
            }

            if (Program.SingleInstance is { } singleInstance)
            {
                singleInstance.ShowRequested += () =>
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        ShowMainWindow(desktop, mainWindow);
                        _ = vm.EnsureBackgroundAgentAsync();
                    });
            }

            desktop.ShutdownRequested += (_, _) =>
            {
                mainWindow.PersistWindowBoundsImmediate();
#if DEBUG
                try { Program.DebugAgent?.Dispose(); }
                catch (Exception) { /* UI shutdown must still complete. */ }
#endif
                try
                {
                    (Services?.GetService<IBrowserFaviconProvider>() as IDisposable)?.Dispose();
                }
                catch
                {
                    // Non-fatal on shutdown
                }
                try
                {
                    var bg = Services?.GetService<IBackgroundCollectionService>();
                    if (bg is not null)
                    {
                        Task.Run(() => bg.StopAsync()).Wait(TimeSpan.FromMilliseconds(800));
                    }
                }
                catch
                {
                    // Non-fatal on shutdown
                }

                try
                {
                    Program.SingleInstance?.Dispose();
                }
                catch
                {
                    // Non-fatal on shutdown
                }

                // Workaround for macOS AvaloniaNative + .NET 11 CoreCLR shutdown race:
                // NSApplication.terminate: calls exit(0) -> __cxa_finalize_ranges ->
                // libAvaloniaNative ComPtr<IAvnDispatcher>::~ComPtr() calling into managed Release()
                // after CoreCLR EbrCollector detached the thread, causing SIGABRT crash dialogs.
                if (OperatingSystem.IsMacOS())
                {
                    Program.ExitMacProcessCleanly(0);
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void ShowMainWindow(IClassicDesktopStyleApplicationLifetime desktop, MainWindow mainWindow)
    {
        desktop.MainWindow ??= mainWindow;
        mainWindow.BringToFront();
    }

    private void OnPreferencesMenuClick(object? sender, EventArgs e)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            _mainWindow is not null &&
            _mainViewModel is not null)
        {
            ShowMainWindow(desktop, _mainWindow);
            _mainViewModel.OpenPreferencesCommand.Execute(null);
        }
    }

    private static void RestoreWindowBounds(MainWindow mainWindow, IConnectionSettingsStore settingsStore)
    {
        try
        {
            var saved = Task.Run(() => settingsStore.LoadAsync()).GetAwaiter().GetResult();
            if (saved.WindowWidth is >= 840 and <= 6000)
                mainWindow.Width = saved.WindowWidth.Value;
            if (saved.WindowHeight is >= 560 and <= 4000)
                mainWindow.Height = saved.WindowHeight.Value;
            if (saved.IsWindowMaximized)
                mainWindow.WindowState = WindowState.Maximized;
            if (mainWindow.DataContext is MainWindowViewModel vm)
                vm.ApplySavedFilterPanelStates(saved.HistoryFilterExpanded, saved.FavoritesFilterExpanded);
        }
        catch
        {
            // Fall back to default XAML window dimensions
        }
    }

    private static WindowIcon? ApplyAppIcon(Window mainWindow)
    {
        try
        {
            var uri = new Uri($"avares://{typeof(App).Assembly.GetName().Name}/Assets/app-icon.png");
            if (!AssetLoader.Exists(uri))
                return null;

            using var stream = AssetLoader.Open(uri);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();

            ms.Position = 0;
            var icon = new WindowIcon(ms);
            mainWindow.Icon = icon;
            MacDockIconHelper.TrySetDockIcon(bytes);
            mainWindow.Opened += (_, _) =>
            {
                MacDockIconHelper.TrySetDockIcon(bytes);
            };
            return icon;
        }
        catch
        {
            // Non-fatal in headless or restricted environments
            return null;
        }
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddLogging(builder =>
        {
            builder.AddConsole();
            builder.SetMinimumLevel(LogLevel.Information);
        });

        services.AddHttpClient<ITursoPipelineClient, TursoPipelineClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            // Never automatically follow cross-origin redirects that could leak Authorization headers.
            AllowAutoRedirect = false
        });

        services.AddSingleton<IWindowPlatform, DefaultWindowPlatform>();
        services.AddSingleton<IExternalLauncher, DefaultExternalLauncher>();
        services.AddSingleton<IStartupService, OsStartupService>();
        services.AddSingleton<IConnectionSettingsStore, JsonConnectionSettingsStore>();
        services.AddSingleton<ICredentialStore, OsCredentialStore>();
        services.AddSingleton<ITursoConnectionProvider, SavedTursoConnectionProvider>();
        services.AddSingleton<IMySqlConnectionProvider, SavedMySqlConnectionProvider>();
        services.AddSingleton<ICloudStorageProvider, TursoCloudStorageProvider>();
        services.AddSingleton<ICloudStorageProvider, MySqlCloudStorageProvider>();
        services.AddSingleton<ICloudProviderRegistry, CloudProviderRegistry>();
        services.AddSingleton<TursoDeviceRepository>();
        services.AddSingleton<MySqlDeviceRepository>();
        services.AddSingleton<IDeviceRepository, RoutingDeviceRepository>();
        services.AddSingleton<TursoHistoryRepository>();
        services.AddSingleton<MySqlHistoryRepository>();
        services.AddSingleton<IHistoryRepository, RoutingHistoryRepository>();
        services.AddSingleton<TursoFavoriteRepository>();
        services.AddSingleton<MySqlFavoriteRepository>();
        services.AddSingleton<IFavoriteRepository, RoutingFavoriteRepository>();
        services.AddSingleton<IInstallationIdentityService, InstallationIdentityService>();
        services.AddSingleton<IBrowserDiscovery, MultiBrowserDiscovery>();
        services.AddSingleton<IPendingQueue, EncryptedSqlitePendingQueue>();
        services.AddSingleton<IHistorySyncOrchestrator, HistorySyncOrchestrator>();
        services.AddSingleton<IHistoryExporter, HistoryExporter>();
        services.AddSingleton<IBackgroundCollectionService, BackgroundCollectionService>();
        services.AddSingleton<IBrowserFaviconProvider, LocalBrowserFaviconProvider>();
        services.AddSingleton<IFaviconService, FaviconService>();
        services.AddSingleton<IAppUpdateService, AppUpdateService>();
        services.AddTransient<MainWindowViewModel>();
    }
}
