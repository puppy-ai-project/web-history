using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using HistoryManager.App.Controls;
using HistoryManager.App.ViewModels;

namespace HistoryManager.App.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private bool _isManualResizing;
    private WindowEdge _resizeEdge;
    private PixelPoint _resizeStartScreen;
    private PixelPoint _resizeStartWindowPos;
    private Size _resizeStartSize;
    private double _lastNormalWidth = 1180;
    private double _lastNormalHeight = 760;
    private bool _hasOpened;
    private CancellationTokenSource? _boundsSaveCts;
    private const double ScrollToTopThreshold = 240;
    private ItemsControl? _historyDayGroupsControl;
    private ScrollToTopButton? _historyScrollToTopButton;
    private ScrollToTopButton? _trashScrollToTopButton;
    private ScrollToTopButton? _favoritesScrollToTopButton;

    public bool AllowClose { get; set; }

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
        var favoriteRepo = new Infrastructure.Turso.TursoFavoriteRepository(turso, connProvider);
        var identity = new Infrastructure.Settings.InstallationIdentityService(settings, deviceRepo, platform);
        var discovery = new Collectors.Chromium.ChromiumBrowserDiscovery();
        var queue = new Infrastructure.Queue.EncryptedSqlitePendingQueue(creds);
        var orchestrator = new Infrastructure.Sync.HistorySyncOrchestrator(deviceRepo, historyRepo, queue, Microsoft.Extensions.Logging.Abstractions.NullLogger<Infrastructure.Sync.HistorySyncOrchestrator>.Instance);
        var exporter = new Infrastructure.Export.HistoryExporter(historyRepo);
        var launcher = new Platform.DefaultExternalLauncher();
        var bg = new Services.BackgroundCollectionService(discovery, identity, deviceRepo, orchestrator, Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.BackgroundCollectionService>.Instance);
        return new MainWindowViewModel(platform, registry, settings, creds, deviceRepo, historyRepo, identity, discovery, queue, orchestrator, exporter, launcher, bg, favoriteRepository: favoriteRepo);
    }

    public MainWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.MinimizeRequested += () => WindowState = WindowState.Minimized;
        _viewModel.MaximizeRestoreRequested += ToggleMaximizeRestore;
        _viewModel.CloseRequested += Close;
        _viewModel.ThemeModeChanged += mode =>
        {
            if (Application.Current is not null)
            {
                Application.Current.RequestedThemeVariant = mode switch
                {
                    "dark" => ThemeVariant.Dark,
                    "light" => ThemeVariant.Light,
                    _ => ThemeVariant.Default
                };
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
        _viewModel.OpenPreferencesRequested += OpenPreferencesWindow;
        if (this.FindControl<PreferencesWindow>("PreferencesPanel") is { } prefPanel)
        {
            prefPanel.CloseRequested += () => _viewModel.IsPreferencesOpen = false;
        }

        PropertyChanged += (_, args) =>
        {
            if (args.Property == WindowStateProperty)
            {
                var isMax = WindowState == WindowState.Maximized;
                _viewModel.IsMaximized = isMax;
                var radius = isMax ? new CornerRadius(0) : new CornerRadius(12);
                if (this.FindControl<Border>("WindowChromeClip") is { } clip)
                    clip.CornerRadius = radius;
                if (this.FindControl<Border>("WindowChromeBorder") is { } border)
                    border.CornerRadius = radius;

                if (_hasOpened)
                {
                    ScheduleWindowBoundsSave();
                }
            }
            else if (args.Property == ClientSizeProperty && WindowState == WindowState.Normal)
            {
                var size = ClientSize;
                if (size.Width >= MinWidth && size.Height >= MinHeight)
                {
                    _lastNormalWidth = size.Width;
                    _lastNormalHeight = size.Height;
                    if (_hasOpened && !_isManualResizing)
                    {
                        ScheduleWindowBoundsSave();
                    }
                }
            }
        };

        Opened += async (_, _) =>
        {
            if (WindowState == WindowState.Normal && Width >= MinWidth && Height >= MinHeight)
            {
                _lastNormalWidth = Width;
                _lastNormalHeight = Height;
            }
            _hasOpened = true;
            await _viewModel.LoadSavedConnectionAsync();
        };

        Activated += (_, _) => _ = _viewModel.RefreshBrowserPermissionStateAsync();
        Closing += (_, _) => PersistWindowBoundsImmediate();

        AddHandler(PointerPressedEvent, OnWindowTunnelPointerPressed, RoutingStrategies.Tunnel);
    }

    public void BringToFront()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private void ScheduleWindowBoundsSave()
    {
        _boundsSaveCts?.Cancel();
        _boundsSaveCts?.Dispose();
        _boundsSaveCts = new CancellationTokenSource();
        var ct = _boundsSaveCts.Token;
        var width = _lastNormalWidth;
        var height = _lastNormalHeight;
        var isMax = WindowState == WindowState.Maximized;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, ct);
                await _viewModel.SaveWindowBoundsAsync(width, height, isMax, ct);
            }
            catch (OperationCanceledException)
            {
                // Debounced
            }
        }, ct);
    }

    internal void PersistWindowBoundsImmediate()
    {
        _boundsSaveCts?.Cancel();
        _boundsSaveCts?.Dispose();
        _boundsSaveCts = null;

        if (WindowState == WindowState.Normal && ClientSize.Width >= MinWidth && ClientSize.Height >= MinHeight)
        {
            _lastNormalWidth = ClientSize.Width;
            _lastNormalHeight = ClientSize.Height;
        }

        var width = _lastNormalWidth;
        var height = _lastNormalHeight;
        var isMax = WindowState == WindowState.Maximized;
        try
        {
            Task.Run(() => _viewModel.SaveWindowBoundsAsync(width, height, isMax))
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Non-fatal on shutdown
        }
    }

    private void OnWindowTunnelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var focusManager = TopLevel.GetTopLevel(this)?.FocusManager;
        if (focusManager?.GetFocusedElement() is not TextBox focusedTextBox)
            return;

        if (e.Source is Visual sourceVisual)
        {
            var clickedTextBox = sourceVisual as TextBox ?? sourceVisual.FindAncestorOfType<TextBox>();
            if (ReferenceEquals(clickedTextBox, focusedTextBox))
                return;
        }

        focusManager.ClearFocus();
    }

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OpenPreferencesWindow(bool openAboutTab)
    {
        if (this.FindControl<PreferencesWindow>("PreferencesPanel") is { } prefPanel)
        {
            if (openAboutTab)
                prefPanel.SelectAboutTab();
            else
                prefPanel.SelectGeneralTab();
        }
        _viewModel.IsPreferencesOpen = true;
    }

    private void OnBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnPreferencesPanelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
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
        if (WindowState == WindowState.Maximized || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (sender is Control { Tag: string edgeName } grip &&
            Enum.TryParse<WindowEdge>(edgeName, out var edge))
        {
            if (OperatingSystem.IsWindows())
            {
                BeginResizeDrag(edge, e);
                return;
            }

            // Avalonia.Native on macOS does not support BeginResizeDrag with SystemDecorations=None;
            // perform smooth pointer-captured manual resize instead.
            _isManualResizing = true;
            _resizeEdge = edge;
            _resizeStartScreen = this.PointToScreen(e.GetPosition(this));
            _resizeStartWindowPos = Position;
            _resizeStartSize = new Size(Bounds.Width, Bounds.Height);
            e.Pointer.Capture(grip);
            e.Handled = true;
        }
    }

    private void OnResizePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isManualResizing)
            return;

        var currentScreen = this.PointToScreen(e.GetPosition(this));
        var scale = RenderScaling > 0 ? RenderScaling : 1.0;
        var dxDip = (currentScreen.X - _resizeStartScreen.X) / scale;
        var dyDip = (currentScreen.Y - _resizeStartScreen.Y) / scale;

        var newWidth = _resizeStartSize.Width;
        var newHeight = _resizeStartSize.Height;
        var newX = _resizeStartWindowPos.X;
        var newY = _resizeStartWindowPos.Y;

        var isEast = _resizeEdge is WindowEdge.East or WindowEdge.NorthEast or WindowEdge.SouthEast;
        var isWest = _resizeEdge is WindowEdge.West or WindowEdge.NorthWest or WindowEdge.SouthWest;
        var isSouth = _resizeEdge is WindowEdge.South or WindowEdge.SouthEast or WindowEdge.SouthWest;
        var isNorth = _resizeEdge is WindowEdge.North or WindowEdge.NorthEast or WindowEdge.NorthWest;

        if (isEast)
        {
            newWidth = Math.Max(MinWidth, _resizeStartSize.Width + dxDip);
        }
        else if (isWest)
        {
            var clampedWidth = Math.Max(MinWidth, _resizeStartSize.Width - dxDip);
            var actualDeltaDip = _resizeStartSize.Width - clampedWidth;
            newWidth = clampedWidth;
            newX = _resizeStartWindowPos.X + (int)Math.Round(actualDeltaDip * scale);
        }

        if (isSouth)
        {
            newHeight = Math.Max(MinHeight, _resizeStartSize.Height + dyDip);
        }
        else if (isNorth)
        {
            var clampedHeight = Math.Max(MinHeight, _resizeStartSize.Height - dyDip);
            var actualDeltaDip = _resizeStartSize.Height - clampedHeight;
            newHeight = clampedHeight;
            newY = _resizeStartWindowPos.Y + (int)Math.Round(actualDeltaDip * scale);
        }

        if (isWest || isNorth)
        {
            Position = new PixelPoint(newX, newY);
        }

        Width = newWidth;
        Height = newHeight;
        e.Handled = true;
    }

    private void OnResizePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isManualResizing)
            return;

        _isManualResizing = false;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (WindowState == WindowState.Normal && Width >= MinWidth && Height >= MinHeight)
        {
            _lastNormalWidth = Width;
            _lastNormalHeight = Height;
            ScheduleWindowBoundsSave();
        }
    }

    private void OnTimelineRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: VisitItemViewModel item })
        {
            item.IsExpanded = !item.IsExpanded;
        }
    }

    private void OnFavoriteRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: FavoriteItemViewModel item })
        {
            item.IsExpanded = !item.IsExpanded;
        }
    }

    private void OnHistoryScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var scrollViewer = sender as ScrollViewer;
        if (scrollViewer is null || !scrollViewer.IsEffectivelyVisible) return;

        var backToTop = _historyScrollToTopButton ??= this.FindControl<ScrollToTopButton>("HistoryScrollToTopButton");
        if (backToTop is not null)
        {
            backToTop.IsShown = scrollViewer.Offset.Y > ScrollToTopThreshold;
        }

        var dayGroupsControl = _historyDayGroupsControl ??= this.FindControl<ItemsControl>("DayGroupsControl");
        if (scrollViewer is null || dayGroupsControl is null || _viewModel.HistoryDayGroups.Count == 0)
        {
            _viewModel.IsStickyHeaderVisible = false;
            _viewModel.StickyDayGroup = null;
            return;
        }

        if (scrollViewer.Offset.Y <= 12)
        {
            _viewModel.IsStickyHeaderVisible = false;
            _viewModel.StickyDayGroup = null;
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
            _viewModel.StickyDayGroup = activeGroup;
            _viewModel.StickyDateHeaderTitle = activeGroup.DateHeader;
            _viewModel.StickyDateHeaderCount = activeGroup.CountLabel;
            _viewModel.IsStickyHeaderVisible = true;
        }

        // Infinite scroll: trigger only when user actively scrolls downward near bottom
        if (e.OffsetDelta.Y > 0 &&
            scrollViewer.Extent.Height > scrollViewer.Viewport.Height + 10 &&
            _viewModel.HasMoreHistory &&
            !_viewModel.IsLoadingMore &&
            !_viewModel.IsSearching &&
            _viewModel.IsConnected)
        {
            var remaining = scrollViewer.Extent.Height - (scrollViewer.Offset.Y + scrollViewer.Viewport.Height);
            if (remaining <= 180)
            {
                _ = _viewModel.TryLoadMoreHistoryAsync();
            }
        }
    }

    private void OnTrashScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll || !scroll.IsEffectivelyVisible) return;

        var backToTop = _trashScrollToTopButton ??= this.FindControl<ScrollToTopButton>("TrashScrollToTopButton");
        if (backToTop is not null)
        {
            backToTop.IsShown = scroll.Offset.Y > ScrollToTopThreshold;
        }

        if (e.OffsetDelta.Y <= 0 ||
            scroll.Extent.Height <= scroll.Viewport.Height + 10 || !_viewModel.TrashHasMore ||
            _viewModel.IsTrashLoading || _viewModel.IsTrashLoadingMore) return;
        if (scroll.Extent.Height - (scroll.Offset.Y + scroll.Viewport.Height) <= 180)
            _ = _viewModel.LoadMoreTrashCommand.ExecuteAsync(null);
    }

    private void OnFavoritesScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll || !scroll.IsEffectivelyVisible) return;

        var backToTop = _favoritesScrollToTopButton ??= this.FindControl<ScrollToTopButton>("FavoritesScrollToTopButton");
        if (backToTop is not null)
        {
            backToTop.IsShown = scroll.Offset.Y > ScrollToTopThreshold;
        }
    }
}
