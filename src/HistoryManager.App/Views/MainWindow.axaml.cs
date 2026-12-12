using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Styling;
using HistoryManager.App.ViewModels;

namespace HistoryManager.App.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;

    public MainWindow() : this(CreateDesignTimeViewModel())
    {
    }

    private static MainWindowViewModel CreateDesignTimeViewModel()
    {
        var platform = new Platform.DefaultWindowPlatform();
        var turso = new Infrastructure.Turso.TursoPipelineClient(new HttpClient(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Infrastructure.Turso.TursoPipelineClient>.Instance);
        var registry = new Infrastructure.Turso.CloudProviderRegistry([new Infrastructure.Turso.TursoCloudStorageProvider(turso)]);
        var settings = new Infrastructure.Settings.JsonConnectionSettingsStore();
        var creds = new Platform.OsCredentialStore();
        var connProvider = new Infrastructure.Turso.SavedTursoConnectionProvider(settings, creds);
        var deviceRepo = new Infrastructure.Turso.TursoDeviceRepository(turso, connProvider);
        var historyRepo = new Infrastructure.Turso.TursoHistoryRepository(turso, connProvider, deviceRepo);
        var identity = new Infrastructure.Settings.InstallationIdentityService(settings, deviceRepo, platform);
        var discovery = new Collectors.Chromium.ChromiumBrowserDiscovery();
        var queue = new Infrastructure.Queue.EncryptedSqlitePendingQueue(creds);
        var orchestrator = new Infrastructure.Sync.HistorySyncOrchestrator(deviceRepo, historyRepo, queue, Microsoft.Extensions.Logging.Abstractions.NullLogger<Infrastructure.Sync.HistorySyncOrchestrator>.Instance);
        var exporter = new Infrastructure.Export.HistoryExporter(historyRepo);
        var launcher = new Platform.DefaultExternalLauncher();
        var bg = new Services.BackgroundCollectionService(discovery, identity, orchestrator, Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.BackgroundCollectionService>.Instance);
        return new MainWindowViewModel(platform, registry, settings, creds, deviceRepo, historyRepo, identity, discovery, queue, orchestrator, exporter, launcher, bg);
    }

    public MainWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.MinimizeRequested += () => WindowState = WindowState.Minimized;
        _viewModel.MaximizeRestoreRequested += ToggleMaximizeRestore;
        _viewModel.CloseRequested += Close;
        _viewModel.ThemeChanged += isDark =>
        {
            if (Application.Current is not null)
            {
                Application.Current.RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
            }
        };
        _viewModel.CopyTextRequested += async text =>
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(text);
            }
        };

        PropertyChanged += (_, args) =>
        {
            if (args.Property == WindowStateProperty)
            {
                _viewModel.IsMaximized = WindowState == WindowState.Maximized;
            }
        };

        Opened += async (_, _) => await _viewModel.LoadSavedConnectionAsync();
    }

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        ToggleMaximizeRestore();
    }

    private void OnResizePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (sender is Control { Tag: string edgeName } &&
            Enum.TryParse<WindowEdge>(edgeName, out var edge))
        {
            BeginResizeDrag(edge, e);
        }
    }

    private void OnTimelineRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: VisitItemViewModel item })
        {
            item.IsExpanded = !item.IsExpanded;
        }
    }

    private void OnHistoryScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var scrollViewer = this.FindControl<ScrollViewer>("HistoryScrollViewer");
        var dayGroupsControl = this.FindControl<ItemsControl>("DayGroupsControl");
        if (scrollViewer is null || dayGroupsControl is null || _viewModel.HistoryDayGroups.Count == 0)
        {
            _viewModel.IsStickyHeaderVisible = false;
            return;
        }

        if (scrollViewer.Offset.Y <= 12)
        {
            _viewModel.IsStickyHeaderVisible = false;
            return;
        }

        HistoryDayGroupViewModel? activeGroup = _viewModel.HistoryDayGroups[0];
        for (var i = 0; i < _viewModel.HistoryDayGroups.Count; i++)
        {
            if (dayGroupsControl.ContainerFromIndex(i) is Control container)
            {
                var pos = container.TranslatePoint(new Point(0, 0), scrollViewer);
                if (pos.HasValue && pos.Value.Y <= 16)
                {
                    activeGroup = _viewModel.HistoryDayGroups[i];
                }
            }
        }

        if (activeGroup is not null)
        {
            _viewModel.StickyDateHeaderTitle = activeGroup.DateHeader;
            _viewModel.StickyDateHeaderCount = activeGroup.CountLabel;
            _viewModel.IsStickyHeaderVisible = true;
        }
    }
}
