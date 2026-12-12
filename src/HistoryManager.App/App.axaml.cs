using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using HistoryManager.App.Services;
using HistoryManager.App.ViewModels;
using HistoryManager.App.Views;
using HistoryManager.Collectors;
using HistoryManager.Core.Interfaces;
using HistoryManager.Infrastructure.Export;
using HistoryManager.Infrastructure.Queue;
using HistoryManager.Infrastructure.Settings;
using HistoryManager.Infrastructure.Sync;
using HistoryManager.Infrastructure.Turso;
using HistoryManager.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HistoryManager.App;

public partial class App : Application
{
    public IServiceProvider? Services { get; private set; }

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
            var vm = Services.GetRequiredService<MainWindowViewModel>();
            var mainWindow = new MainWindow(vm);
            RestoreWindowBounds(mainWindow, Services.GetRequiredService<IConnectionSettingsStore>());
            ApplyAppIcon(mainWindow);
            desktop.MainWindow = mainWindow;
        }

        base.OnFrameworkInitializationCompleted();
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
        }
        catch
        {
            // Fall back to default XAML window dimensions
        }
    }

    private static void ApplyAppIcon(Window mainWindow)
    {
        try
        {
            var uri = new Uri("avares://HistoryManager.App/Assets/app-icon.png");
            if (!AssetLoader.Exists(uri))
                return;

            using var stream = AssetLoader.Open(uri);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();

            ms.Position = 0;
            mainWindow.Icon = new WindowIcon(ms);
            MacDockIconHelper.TrySetDockIcon(bytes);
            mainWindow.Opened += (_, _) =>
            {
                MacDockIconHelper.TrySetDockIcon(bytes);
            };
        }
        catch
        {
            // Non-fatal in headless or restricted environments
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
        services.AddSingleton<IConnectionSettingsStore, JsonConnectionSettingsStore>();
        services.AddSingleton<ICredentialStore, OsCredentialStore>();
        services.AddSingleton<ITursoConnectionProvider, SavedTursoConnectionProvider>();
        services.AddSingleton<ICloudStorageProvider, TursoCloudStorageProvider>();
        services.AddSingleton<ICloudProviderRegistry, CloudProviderRegistry>();
        services.AddSingleton<IDeviceRepository, TursoDeviceRepository>();
        services.AddSingleton<IHistoryRepository, TursoHistoryRepository>();
        services.AddSingleton<IFavoriteRepository, TursoFavoriteRepository>();
        services.AddSingleton<IInstallationIdentityService, InstallationIdentityService>();
        services.AddSingleton<IBrowserDiscovery, MultiBrowserDiscovery>();
        services.AddSingleton<IPendingQueue, EncryptedSqlitePendingQueue>();
        services.AddSingleton<IHistorySyncOrchestrator, HistorySyncOrchestrator>();
        services.AddSingleton<IHistoryExporter, HistoryExporter>();
        services.AddSingleton<IBackgroundCollectionService, BackgroundCollectionService>();
        services.AddSingleton<IFaviconService, FaviconService>();
        services.AddSingleton<IAppUpdateService, AppUpdateService>();
        services.AddTransient<MainWindowViewModel>();
    }
}
