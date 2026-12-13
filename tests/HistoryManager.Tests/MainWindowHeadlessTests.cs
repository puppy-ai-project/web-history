using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using HistoryManager.App;
using HistoryManager.App.ViewModels;
using HistoryManager.App.Views;
using HistoryManager.Core.Models;
using HistoryManager.Platform;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(HistoryManager.Tests.TestAppBuilder))]

namespace HistoryManager.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App.App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class MainWindowHeadlessTests
{
    [AvaloniaFact]
    public void MainWindow_UsesSystemDecorationsNone_AndMacOsPlacesControlsOnLeft()
    {
        var vm = CreateTestViewModel(PlatformKind.MacOS);
        var window = new MainWindow(vm);
        window.Show();

        Assert.Equal(SystemDecorations.None, window.SystemDecorations);

        var leftControls = window.FindControl<StackPanel>("LeftWindowControls");
        var rightControls = window.FindControl<StackPanel>("RightWindowControls");
        var closeBtn = window.FindControl<Button>("MacCloseButton");

        Assert.NotNull(leftControls);
        Assert.NotNull(rightControls);
        Assert.NotNull(closeBtn);
        Assert.True(leftControls.IsVisible);
        Assert.False(rightControls.IsVisible);
        Assert.Equal("关闭窗口", AutomationProperties.GetName(closeBtn));

        window.Close();
    }

    [AvaloniaFact]
    public void MainWindow_WindowsPlacesControlsOnRight()
    {
        var vm = CreateTestViewModel(PlatformKind.Windows);
        var window = new MainWindow(vm);
        window.Show();

        var leftControls = window.FindControl<StackPanel>("LeftWindowControls");
        var rightControls = window.FindControl<StackPanel>("RightWindowControls");

        Assert.NotNull(leftControls);
        Assert.NotNull(rightControls);
        Assert.False(leftControls.IsVisible);
        Assert.True(rightControls.IsVisible);

        window.Close();
    }

    [AvaloniaFact]
    public void PreferencesNavigationShowsOnlySelectedCategory()
    {
        var preferences = new PreferencesWindow();
        var general = preferences.FindControl<StackPanel>("GeneralPage")!;
        var collection = preferences.FindControl<StackPanel>("CollectionPage")!;
        var history = preferences.FindControl<StackPanel>("HistoryPage")!;
        var about = preferences.FindControl<StackPanel>("AboutPage")!;
        preferences.SelectCollectionTab();
        Assert.True(collection.IsVisible);
        Assert.False(general.IsVisible);
        Assert.False(history.IsVisible);
        Assert.False(about.IsVisible);
        preferences.SelectHistoryTab();
        Assert.True(history.IsVisible);
        Assert.False(collection.IsVisible);
        preferences.SelectAboutTab();
        Assert.True(about.IsVisible);
        Assert.False(history.IsVisible);
        preferences.SelectGeneralTab();
        Assert.True(general.IsVisible);
        Assert.False(about.IsVisible);
    }

    [AvaloniaFact]
    public async Task PermissionWarningRefreshesWithoutNavigating()
    {
        var discovery = new MutablePermissionDiscovery();
        var vm = CreateTestViewModel(PlatformKind.MacOS, discovery);
        var previousTab = vm.SelectedNavIndex;
        await vm.RefreshBrowserPermissionStateAsync();
        Assert.True(vm.ShowPermissionBanner);
        Assert.Contains("Chrome", vm.InaccessibleBrowsersSummary);
        Assert.Equal(previousTab, vm.SelectedNavIndex);
        discovery.Accessible = true;
        await vm.RefreshBrowserPermissionStateAsync();
        Assert.False(vm.ShowPermissionBanner);
    }

    private sealed class MutablePermissionDiscovery : Core.Interfaces.IBrowserDiscovery
    {
        public bool Accessible;
        public Task<IReadOnlyList<BrowserProfileInfo>> DiscoverProfilesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BrowserProfileInfo>>([new("chrome", "test", "test", "test", Accessible)]);
    }

    private static MainWindowViewModel CreateTestViewModel(PlatformKind platformKind, Core.Interfaces.IBrowserDiscovery? discoveryOverride = null)
    {
        var platform = new DefaultWindowPlatform(platformKind);
        var turso = new Infrastructure.Turso.TursoPipelineClient(new HttpClient(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Infrastructure.Turso.TursoPipelineClient>.Instance);
        var registry = new Infrastructure.Turso.CloudProviderRegistry([new Infrastructure.Turso.TursoCloudStorageProvider(turso)]);
        var settings = new InMemorySettingsStore();
        var creds = new InMemoryCredentialStore();
        var connProvider = new Infrastructure.Turso.SavedTursoConnectionProvider(settings, creds);
        var deviceRepo = new Infrastructure.Turso.TursoDeviceRepository(turso, connProvider);
        var historyRepo = new Infrastructure.Turso.TursoHistoryRepository(turso, connProvider, deviceRepo);
        var identity = new Infrastructure.Settings.InstallationIdentityService(settings, deviceRepo, platform);
        var discovery = discoveryOverride ?? new Collectors.Chromium.ChromiumBrowserDiscovery([]);
        var queue = new Infrastructure.Queue.EncryptedSqlitePendingQueue(Path.Combine(Path.GetTempPath(), $"hm_ui_test_{Guid.NewGuid():N}.db"), creds);
        var orchestrator = new Infrastructure.Sync.HistorySyncOrchestrator(deviceRepo, historyRepo, queue, Microsoft.Extensions.Logging.Abstractions.NullLogger<Infrastructure.Sync.HistorySyncOrchestrator>.Instance);
        var exporter = new Infrastructure.Export.HistoryExporter(historyRepo);
        var launcher = new Platform.DefaultExternalLauncher();
        var bg = new App.Services.BackgroundCollectionService(discovery, identity, deviceRepo, orchestrator, Microsoft.Extensions.Logging.Abstractions.NullLogger<App.Services.BackgroundCollectionService>.Instance);
        return new MainWindowViewModel(platform, registry, settings, creds, deviceRepo, historyRepo, identity, discovery, queue, orchestrator, exporter, launcher, bg);
    }

    private sealed class InMemorySettingsStore : Core.Interfaces.IConnectionSettingsStore
    {
        private Core.Interfaces.ConnectionSettings _settings = new(null);
        public Task<Core.Interfaces.ConnectionSettings> LoadAsync(CancellationToken ct = default) => Task.FromResult(_settings);
        public Task SaveAsync(Core.Interfaces.ConnectionSettings settings, CancellationToken ct = default) { _settings = settings; return Task.CompletedTask; }
    }

    private sealed class InMemoryCredentialStore : Core.Interfaces.ICredentialStore
    {
        private readonly Dictionary<string, string> _map = new();
        public Task SaveSecretAsync(string key, string secret, CancellationToken ct = default) { _map[key] = secret; return Task.CompletedTask; }
        public Task<string?> GetSecretAsync(string key, CancellationToken ct = default) => Task.FromResult(_map.TryGetValue(key, out var v) ? v : null);
        public Task DeleteSecretAsync(string key, CancellationToken ct = default) { _map.Remove(key); return Task.CompletedTask; }
    }
}
