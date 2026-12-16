using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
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
    private MacFullScreen? _mac;
    private (PixelPoint Position, Size Size)? _beforeFullScreen;
    private CancellationTokenSource? _boundsSaveCts;
    private const double ScrollToTopThreshold = 240;
    private ScrollViewer? _historyScrollViewer;
    private ScrollViewer? _trashScrollViewer;
    private ScrollViewer? _favoritesScrollViewer;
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
        if (OperatingSystem.IsMacOS() && viewModel.WindowControlsOnLeft)
        {
            SystemDecorations = SystemDecorations.Full;
            ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome;
            ExtendClientAreaTitleBarHeightHint = 0;
            ExtendClientAreaToDecorationsHint = true;
        }
        DataContext = _viewModel;

        _viewModel.MinimizeRequested += () => WindowState = WindowState.Minimized;
        _viewModel.MaximizeRestoreRequested += ToggleMaximizeRestore;
        _viewModel.CloseRequested += Close;
        _viewModel.RestartRequested += () =>
        {
            if (!Program.TryStartReplacement()) return false;
            Dispatcher.UIThread.Post(Close);
            return true;
        };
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
        _viewModel.HistoryScrollToTopRequested += ResetHistoryScrollToTop;
        _viewModel.TrashScrollToTopRequested += ResetTrashScrollToTop;
        _viewModel.FavoritesScrollToTopRequested += ResetFavoritesScrollToTop;
        if (this.FindControl<PreferencesWindow>("PreferencesPanel") is { } prefPanel)
        {
            prefPanel.CloseRequested += () => _viewModel.IsPreferencesOpen = false;
        }

        if (this.FindControl<Border>("WindowChromeClip") is { } chromeClip)
        {
            chromeClip.SizeChanged += (_, _) => UpdateWindowChromeClip();
        }

        PropertyChanged += (_, args) =>
        {
            if (args.Property == WindowStateProperty)
            {
                UpdateChrome();
                if (_mac is { Busy: true }) return;
                if (_hasOpened)
                {
                    ScheduleWindowBoundsSave();
                }
            }
            else if (args.Property == ClientSizeProperty && _mac is { Busy: true, Active: true } &&
                     _beforeFullScreen is { } original && ClientSize == original.Size)
            {
                RestoreMacPosition(original);
            }
            else if (args.Property == ClientSizeProperty && WindowState == WindowState.Normal && !IsMacFullScreenOrTransitioning)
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

        Closed += (_, _) => { _mac?.Dispose(); _mac = null; };
        Opened += async (_, _) =>
        {
            HistoryList?.ApplyTemplate();
            TrashList?.ApplyTemplate();
            FavoritesList?.ApplyTemplate();
            if (WindowState == WindowState.Normal && Width >= MinWidth && Height >= MinHeight)
            {
                _lastNormalWidth = Width;
                _lastNormalHeight = Height;
            }
            _mac ??= MacFullScreen.Attach(this, OnMacTransition, UpdateChrome);
            UpdateChrome();
            _hasOpened = true;
            await _viewModel.LoadSavedConnectionAsync();
        };

        Activated += (_, _) => _ = _viewModel.RefreshBrowserPermissionStateAsync();
        Closing += (_, _) => PersistWindowBoundsImmediate();

        if (OperatingSystem.IsMacOS())
            AddHandler(KeyDownEvent, OnMacKeyDown, RoutingStrategies.Tunnel);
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

    private bool IsMacFullScreenOrTransitioning => _mac is { Busy: true } or { Active: true };
    private bool PersistAsZoomed => IsMacFullScreenOrTransitioning
        ? _mac!.WasZoomed : WindowState == WindowState.Maximized;

    private void ScheduleWindowBoundsSave()
    {
        _boundsSaveCts?.Cancel();
        _boundsSaveCts?.Dispose();
        _boundsSaveCts = new CancellationTokenSource();
        var ct = _boundsSaveCts.Token;
        var width = _lastNormalWidth;
        var height = _lastNormalHeight;
        var isMax = PersistAsZoomed;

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

        if (!IsMacFullScreenOrTransitioning && WindowState == WindowState.Normal && ClientSize.Width >= MinWidth && ClientSize.Height >= MinHeight)
        {
            _lastNormalWidth = ClientSize.Width;
            _lastNormalHeight = ClientSize.Height;
        }

        var width = _lastNormalWidth;
        var height = _lastNormalHeight;
        var isMax = PersistAsZoomed;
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

    private void OnMacKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F || e.KeyModifiers != (KeyModifiers.Control | KeyModifiers.Meta)) return;
        e.Handled = true;
        ToggleMaximizeRestore();
    }

    private void ToggleMaximizeRestore()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_mac is { Busy: true }) return;
        if (_viewModel.WindowControlsOnLeft && OperatingSystem.IsMacOS())
        {
            var active = _mac?.Active ?? WindowState == WindowState.FullScreen;
            if (!active && _mac?.OptionDown == true)
            {
                _mac.ToggleZoom(this);
                return;
            }
            _mac?.Begin(WindowState == WindowState.Maximized);
            if (!active) _mac?.RevealForEntry(this);
            WindowState = active ? WindowState.Normal : WindowState.FullScreen;
            return;
        }

        ToggleWindowZoom();
    }

    private void ToggleWindowZoom()
    {
        if (WindowState == WindowState.FullScreen) return;
        if (_mac != null)
        {
            _mac.ToggleZoom(this);
            return;
        }
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnMacTransition()
    {
        if (_mac is not { } mac) return;
        if (mac.Busy)
        {
            // Capture once before AppKit starts resizing. Exit also calls Begin.
            if (!mac.Active && !mac.WasZoomed && WindowState == WindowState.Normal)
                _beforeFullScreen ??= (Position, ClientSize);
            UpdateChrome();
            return;
        }

        if (mac.Active)
        {
            if (WindowState != WindowState.FullScreen)
                WindowState = WindowState.FullScreen;
        }
        else
        {
            WindowState = mac.WasZoomed ? WindowState.Maximized : WindowState.Normal;
            if (_beforeFullScreen is { } frame && !mac.WasZoomed)
            {
                // A borderless NSWindow can retain its Space dimensions after DidExit.
                Width = _lastNormalWidth = frame.Size.Width;
                Height = _lastNormalHeight = frame.Size.Height;
                RestoreMacPosition(frame);
            }
            _beforeFullScreen = null;
        }
        UpdateChrome();
        if (_hasOpened) ScheduleWindowBoundsSave();
    }

    private void RestoreMacPosition((PixelPoint Position, Size Size) frame)
    {
        if (Position == frame.Position) return;
        var rect = new PixelRect(frame.Position, new PixelSize((int)frame.Size.Width, (int)frame.Size.Height));
        if (Screens.All.Any(screen => screen.Bounds.Intersects(rect)))
            Position = frame.Position;
    }

    private void UpdateChrome()
    {
        var busy = _mac?.Busy == true;
        var full = _mac?.Active ?? WindowState == WindowState.FullScreen;
        var expanded = full || busy || WindowState == WindowState.Maximized;
        _viewModel.IsMaximized = _viewModel.WindowControlsOnLeft ? full : expanded;
        MacMaximizeButton.IsEnabled = !busy;
        MacMinimizeButton.IsEnabled = !busy && !full;
        WindowChromeClip.Padding = _mac?.SafeArea ?? default;
        WindowChromeClip.CornerRadius = WindowChromeBorder.CornerRadius = new CornerRadius(expanded ? 0 : 12);
        WindowChromeBorder.IsVisible = !full && !busy;
        ResizeGrips.IsVisible = !expanded && _mac == null;
        UpdateWindowChromeClip();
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
        if (WindowState == WindowState.FullScreen || _mac?.Busy == true)
            return;

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v && (v is Button || v.FindAncestorOfType<Button>() != null)) return;
        ToggleWindowZoom();
    }

    private void OnResizePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState is WindowState.Maximized or WindowState.FullScreen || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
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
            _viewModel.ToggleHistoryVisitExpanded(item);
            e.Handled = true;
        }
    }

    private void OnTrashRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: VisitItemViewModel item })
        {
            _viewModel.ToggleTrashVisitExpanded(item);
            e.Handled = true;
        }
    }

    private void OnFavoriteRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: FavoriteItemViewModel item })
        {
            _viewModel.ToggleFavoriteExpanded(item);
            e.Handled = true;
        }
    }

    private void OnHistoryTemplateApplied(object? sender, Avalonia.Controls.Primitives.TemplateAppliedEventArgs e)
    {
        _historyScrollViewer = e.NameScope.Find<ScrollViewer>("HistoryScrollViewer");
        _historyScrollToTopButton = this.FindControl<ScrollToTopButton>("HistoryScrollToTopButton");
        if (_historyScrollToTopButton is not null)
            _historyScrollToTopButton.TargetScrollViewer = _historyScrollViewer;
    }

    private void OnTrashTemplateApplied(object? sender, Avalonia.Controls.Primitives.TemplateAppliedEventArgs e)
    {
        _trashScrollViewer = e.NameScope.Find<ScrollViewer>("TrashScrollViewer");
        _trashScrollToTopButton = this.FindControl<ScrollToTopButton>("TrashScrollToTopButton");
        if (_trashScrollToTopButton is not null)
            _trashScrollToTopButton.TargetScrollViewer = _trashScrollViewer;
    }

    private void OnFavoritesTemplateApplied(object? sender, Avalonia.Controls.Primitives.TemplateAppliedEventArgs e)
    {
        _favoritesScrollViewer = e.NameScope.Find<ScrollViewer>("FavoritesScrollViewer");
        _favoritesScrollToTopButton = this.FindControl<ScrollToTopButton>("FavoritesScrollToTopButton");
        if (_favoritesScrollToTopButton is not null)
            _favoritesScrollToTopButton.TargetScrollViewer = _favoritesScrollViewer;
    }

    private void ResetHistoryScrollToTop()
    {
        if (HistoryList is not null)
            HistoryList.SelectedIndex = -1;
        _viewModel.IsStickyHeaderVisible = false;
        _viewModel.StickyDayGroup = null;
        ResetScrollViewerToTop(_historyScrollViewer, _historyScrollToTopButton);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_historyScrollViewer is not null)
                _historyScrollViewer.Offset = new Vector(0, 0);
            if (_historyScrollToTopButton is not null)
                _historyScrollToTopButton.IsShown = false;
            _viewModel.IsStickyHeaderVisible = false;
            _viewModel.StickyDayGroup = null;
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void ResetTrashScrollToTop()
    {
        if (TrashList is not null)
            TrashList.SelectedIndex = -1;
        _viewModel.IsTrashStickyHeaderVisible = false;
        _viewModel.TrashStickyDayGroup = null;
        ResetScrollViewerToTop(_trashScrollViewer, _trashScrollToTopButton);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_trashScrollViewer is not null)
                _trashScrollViewer.Offset = new Vector(0, 0);
            if (_trashScrollToTopButton is not null)
                _trashScrollToTopButton.IsShown = false;
            _viewModel.IsTrashStickyHeaderVisible = false;
            _viewModel.TrashStickyDayGroup = null;
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void ResetFavoritesScrollToTop()
    {
        if (FavoritesList is not null)
            FavoritesList.SelectedIndex = -1;
        ResetScrollViewerToTop(_favoritesScrollViewer, _favoritesScrollToTopButton);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_favoritesScrollViewer is not null)
                _favoritesScrollViewer.Offset = new Vector(0, 0);
            if (_favoritesScrollToTopButton is not null)
                _favoritesScrollToTopButton.IsShown = false;
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private static void ResetScrollViewerToTop(ScrollViewer? scrollViewer, ScrollToTopButton? backToTopButton)
    {
        if (scrollViewer is not null)
            scrollViewer.Offset = new Vector(0, 0);
        if (backToTopButton is not null)
            backToTopButton.IsShown = false;
    }

    private void OnHistoryScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer || !scrollViewer.IsEffectivelyVisible) return;
        if (_historyScrollToTopButton is not null)
            _historyScrollToTopButton.IsShown = scrollViewer.Offset.Y > ScrollToTopThreshold;

        // Only inspect realized rows. The day's header itself may already be recycled.
        HistoryDayGroupViewModel? activeGroup = null;
        if (scrollViewer.Offset.Y > 12)
        {
            var nearest = double.NegativeInfinity;
            foreach (var container in HistoryList.GetRealizedContainers())
            {
                if (container.TranslatePoint(default, scrollViewer) is not { } point ||
                    point.Y > 16 || point.Y <= nearest) continue;
                var day = container.DataContext switch
                {
                    HistoryDayGroupViewModel header => header,
                    VisitItemViewModel visit => visit.HistoryGroup,
                    HistoryDetailRow detail => detail.Visit.HistoryGroup,
                    _ => null
                };
                if (day is null) continue;
                nearest = point.Y;
                activeGroup = day;
            }
        }
        _viewModel.IsStickyHeaderVisible = activeGroup != null;
        _viewModel.StickyDayGroup = activeGroup;
        if (activeGroup != null)
        {
            _viewModel.StickyDateHeaderTitle = activeGroup.DateHeader;
            _viewModel.StickyDateHeaderCount = activeGroup.CountLabel;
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
            // Extent is estimated for unrealized, variable-height rows.
            var nearLastRow = HistoryList.ItemsPanelRoot is VirtualizingStackPanel panel &&
                panel.LastRealizedIndex >= HistoryList.ItemCount - 4;
            if (remaining <= 180 || nearLastRow)
                _ = _viewModel.TryLoadMoreHistoryAsync();
        }
    }

    private void OnTrashScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll || !scroll.IsEffectivelyVisible) return;

        if (_trashScrollToTopButton is not null)
            _trashScrollToTopButton.IsShown = scroll.Offset.Y > ScrollToTopThreshold;

        HistoryDayGroupViewModel? activeGroup = null;
        if (scroll.Offset.Y > 12)
        {
            var nearest = double.NegativeInfinity;
            foreach (var container in TrashList.GetRealizedContainers())
            {
                if (container.TranslatePoint(default, scroll) is not { } point ||
                    point.Y > 16 || point.Y <= nearest) continue;
                var day = container.DataContext switch
                {
                    HistoryDayGroupViewModel header => header,
                    VisitItemViewModel visit => visit.HistoryGroup,
                    TrashDetailRow detail => detail.Visit.HistoryGroup,
                    _ => null
                };
                if (day is null) continue;
                nearest = point.Y;
                activeGroup = day;
            }
        }
        _viewModel.IsTrashStickyHeaderVisible = activeGroup != null;
        _viewModel.TrashStickyDayGroup = activeGroup;
        if (activeGroup != null)
        {
            _viewModel.TrashStickyDateHeaderTitle = activeGroup.DateHeader;
            _viewModel.TrashStickyDateHeaderCount = activeGroup.CountLabel;
        }

        if (e.OffsetDelta.Y > 0 &&
            scroll.Extent.Height > scroll.Viewport.Height + 10 &&
            _viewModel.TrashHasMore &&
            !_viewModel.IsTrashLoading &&
            !_viewModel.IsTrashLoadingMore &&
            _viewModel.IsConnected)
        {
            var remaining = scroll.Extent.Height - (scroll.Offset.Y + scroll.Viewport.Height);
            var nearLastRow = TrashList.ItemsPanelRoot is VirtualizingStackPanel panel &&
                panel.LastRealizedIndex >= TrashList.ItemCount - 4;
            if (remaining <= 180 || nearLastRow)
                _ = _viewModel.TryLoadMoreTrashAsync();
        }
    }

    private void OnFavoritesScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll || !scroll.IsEffectivelyVisible) return;

        if (_favoritesScrollToTopButton is not null)
            _favoritesScrollToTopButton.IsShown = scroll.Offset.Y > ScrollToTopThreshold;

        if (e.OffsetDelta.Y > 0 &&
            scroll.Extent.Height > scroll.Viewport.Height + 10 &&
            _viewModel.HasMoreFavorites &&
            !_viewModel.IsLoadingFavorites &&
            !_viewModel.IsFavoritesLoadingMore &&
            _viewModel.IsConnected)
        {
            var remaining = scroll.Extent.Height - (scroll.Offset.Y + scroll.Viewport.Height);
            var nearLastRow = FavoritesList.ItemsPanelRoot is VirtualizingStackPanel panel &&
                panel.LastRealizedIndex >= FavoritesList.ItemCount - 4;
            if (remaining <= 180 || nearLastRow)
                _ = _viewModel.TryLoadMoreFavoritesAsync();
        }
    }

    private void UpdateWindowChromeClip()
    {
        if (this.FindControl<Border>("WindowChromeClip") is not { } clip)
            return;

        var size = clip.Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0)
            return;

        var r = clip.CornerRadius.TopLeft;
        clip.Clip = r > 0
            ? new RectangleGeometry(new Rect(size), r, r)
            : null;
    }
}
