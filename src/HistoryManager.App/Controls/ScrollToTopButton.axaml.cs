using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace HistoryManager.App.Controls;

public partial class ScrollToTopButton : UserControl
{
    private const double SmoothScrollDurationMs = 220;

    public static readonly StyledProperty<bool> IsShownProperty =
        AvaloniaProperty.Register<ScrollToTopButton, bool>(nameof(IsShown));

    public static readonly StyledProperty<ScrollViewer?> TargetScrollViewerProperty =
        AvaloniaProperty.Register<ScrollToTopButton, ScrollViewer?>(nameof(TargetScrollViewer));

    private DispatcherTimer? _scrollTimer;
    private Stopwatch? _scrollStopwatch;
    private double _startOffsetY;
    private double _lastSetOffsetY;

    public bool IsShown
    {
        get => GetValue(IsShownProperty);
        set => SetValue(IsShownProperty, value);
    }

    public ScrollViewer? TargetScrollViewer
    {
        get => GetValue(TargetScrollViewerProperty);
        set => SetValue(TargetScrollViewerProperty, value);
    }

    public ScrollToTopButton()
    {
        InitializeComponent();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopSmoothScroll();
    }

    public void ScrollToTop(bool animate = true)
    {
        var scrollViewer = TargetScrollViewer;
        if (scrollViewer is null)
            return;

        StopSmoothScroll();

        var startY = scrollViewer.Offset.Y;
        if (!animate || startY <= 1)
        {
            scrollViewer.Offset = new Vector(scrollViewer.Offset.X, 0);
            return;
        }

        _startOffsetY = startY;
        _lastSetOffsetY = startY;
        _scrollStopwatch = Stopwatch.StartNew();
        _scrollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnScrollTick);
        _scrollTimer.Start();
    }

    private void OnActionButtonClick(object? sender, RoutedEventArgs e)
    {
        ScrollToTop(animate: true);
    }

    private void OnScrollTick(object? sender, EventArgs e)
    {
        var scrollViewer = TargetScrollViewer;
        if (scrollViewer is null || _scrollStopwatch is null)
        {
            StopSmoothScroll();
            return;
        }

        // 若用户在动画过程中手动大幅改变了滚动位置，立即中止自动滚动
        if (Math.Abs(scrollViewer.Offset.Y - _lastSetOffsetY) > 24)
        {
            StopSmoothScroll();
            return;
        }

        var progress = Math.Clamp(_scrollStopwatch.Elapsed.TotalMilliseconds / SmoothScrollDurationMs, 0.0, 1.0);
        var eased = 1.0 - Math.Pow(1.0 - progress, 3);
        var nextY = _startOffsetY * (1.0 - eased);

        if (progress >= 1.0 || nextY <= 0.5)
        {
            scrollViewer.Offset = new Vector(scrollViewer.Offset.X, 0);
            StopSmoothScroll();
            return;
        }

        _lastSetOffsetY = nextY;
        scrollViewer.Offset = new Vector(scrollViewer.Offset.X, nextY);
    }

    private void StopSmoothScroll()
    {
        if (_scrollTimer is not null)
        {
            _scrollTimer.Stop();
            _scrollTimer.Tick -= OnScrollTick;
            _scrollTimer = null;
        }
        _scrollStopwatch = null;
    }
}
