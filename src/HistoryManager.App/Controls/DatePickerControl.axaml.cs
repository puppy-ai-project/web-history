using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace HistoryManager.App.Controls;

public partial class DatePickerControl : UserControl
{
    public static readonly StyledProperty<DateTime?> SelectedDateProperty =
        AvaloniaProperty.Register<DatePickerControl, DateTime?>(
            nameof(SelectedDate),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string> WatermarkProperty =
        AvaloniaProperty.Register<DatePickerControl, string>(nameof(Watermark), "选择日期");

    public static readonly DirectProperty<DatePickerControl, string> DisplayLabelProperty =
        AvaloniaProperty.RegisterDirect<DatePickerControl, string>(
            nameof(DisplayLabel),
            o => o.DisplayLabel);

    public static readonly DirectProperty<DatePickerControl, bool> HasSelectedDateProperty =
        AvaloniaProperty.RegisterDirect<DatePickerControl, bool>(
            nameof(HasSelectedDate),
            o => o.HasSelectedDate);

    private int _viewYear = DateTime.Now.Year;
    private int _viewMonth = DateTime.Now.Month;
    private DateTime? _pendingDate;
    private bool _isMonthMode;
    private DateTime? _lastDayClickDate;
    private long _lastDayClickTicks;

    public DateTime? SelectedDate
    {
        get => GetValue(SelectedDateProperty);
        set => SetValue(SelectedDateProperty, value);
    }

    public string Watermark
    {
        get => GetValue(WatermarkProperty);
        set => SetValue(WatermarkProperty, value);
    }

    public string DisplayLabel => SelectedDate.HasValue
        ? SelectedDate.Value.ToString("yyyy-MM-dd")
        : Watermark;

    public bool HasSelectedDate => SelectedDate.HasValue;

    public DatePickerControl()
    {
        InitializeComponent();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == SelectedDateProperty || args.Property == WatermarkProperty)
            {
                RaisePropertyChanged(DisplayLabelProperty, string.Empty, DisplayLabel);
                if (args.Property == SelectedDateProperty)
                {
                    RaisePropertyChanged(HasSelectedDateProperty, !HasSelectedDate, HasSelectedDate);
                }
                UpdateDisplayStyle();
                if (CalendarPopup.IsOpen && args.Property == SelectedDateProperty)
                {
                    _pendingDate = SelectedDate?.Date;
                    RenderCalendar();
                }
            }
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateDisplayStyle();
    }

    private void UpdateDisplayStyle()
    {
        if (DisplayText is null) return;
        DisplayText.Opacity = SelectedDate.HasValue ? 1.0 : 0.55;
    }

    private void OnInlineClearClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _pendingDate = null;
        SelectedDate = null;
        if (CalendarPopup.IsOpen)
        {
            CalendarPopup.IsOpen = false;
        }
    }

    private void OnTriggerClick(object? sender, RoutedEventArgs e)
    {
        if (CalendarPopup.IsOpen)
        {
            CalendarPopup.IsOpen = false;
            return;
        }

        _pendingDate = SelectedDate?.Date;
        _lastDayClickDate = null;
        var baseDate = _pendingDate ?? DateTime.Now.Date;
        _viewYear = baseDate.Year;
        _viewMonth = baseDate.Month;
        _isMonthMode = false;
        RenderCalendar();
        CalendarPopup.IsOpen = true;
    }

    private void OnPrevClick(object? sender, RoutedEventArgs e)
    {
        if (_isMonthMode)
        {
            _viewYear--;
        }
        else
        {
            _viewMonth--;
            if (_viewMonth < 1)
            {
                _viewMonth = 12;
                _viewYear--;
            }
        }
        RenderCalendar();
    }

    private void OnNextClick(object? sender, RoutedEventArgs e)
    {
        if (_isMonthMode)
        {
            _viewYear++;
        }
        else
        {
            _viewMonth++;
            if (_viewMonth > 12)
            {
                _viewMonth = 1;
                _viewYear++;
            }
        }
        RenderCalendar();
    }

    private void OnMonthTriggerClick(object? sender, RoutedEventArgs e)
    {
        _isMonthMode = !_isMonthMode;
        RenderCalendar();
    }

    private void OnPresetTodayClick(object? sender, RoutedEventArgs e) => ApplyPreset(DateTime.Now.Date);
    private void OnPresetYesterdayClick(object? sender, RoutedEventArgs e) => ApplyPreset(DateTime.Now.Date.AddDays(-1));
    private void OnPreset7DaysClick(object? sender, RoutedEventArgs e) => ApplyPreset(DateTime.Now.Date.AddDays(-7));
    private void OnPresetMonthStartClick(object? sender, RoutedEventArgs e)
    {
        var today = DateTime.Now.Date;
        ApplyPreset(new DateTime(today.Year, today.Month, 1));
    }

    private void ApplyPreset(DateTime target)
    {
        _pendingDate = target;
        _viewYear = target.Year;
        _viewMonth = target.Month;
        _isMonthMode = false;
        RenderCalendar();
    }

    private void OnClearClick(object? sender, RoutedEventArgs e)
    {
        _pendingDate = null;
        RenderCalendar();
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        SelectedDate = _pendingDate;
        CalendarPopup.IsOpen = false;
    }

    private void RenderCalendar()
    {
        RenderHeader();
        RenderPresets();
        RenderFooter();

        DayViewPanel.IsVisible = !_isMonthMode;
        MonthsGrid.IsVisible = _isMonthMode;

        if (_isMonthMode)
            RenderMonths();
        else
            RenderDays();
    }

    private void RenderHeader()
    {
        if (_isMonthMode)
        {
            HeaderTitleText.Text = $"{_viewYear}年";
            MonthChevronPath.RenderTransform = new RotateTransform(180);
            ToolTip.SetTip(PrevBtn, "上一年");
            ToolTip.SetTip(NextBtn, "下一年");
        }
        else
        {
            HeaderTitleText.Text = $"{_viewYear}年 {_viewMonth}月";
            MonthChevronPath.RenderTransform = new RotateTransform(0);
            ToolTip.SetTip(PrevBtn, "上一月");
            ToolTip.SetTip(NextBtn, "下一月");
        }
    }

    private void RenderPresets()
    {
        var today = DateTime.Now.Date;
        SetActive(PresetTodayBtn, _pendingDate == today);
        SetActive(PresetYesterdayBtn, _pendingDate == today.AddDays(-1));
        SetActive(Preset7DaysBtn, _pendingDate == today.AddDays(-7));
        SetActive(PresetMonthStartBtn, _pendingDate == new DateTime(today.Year, today.Month, 1));
    }

    private static void SetActive(Button btn, bool active)
    {
        btn.Classes.Set("active", active);
    }

    private void RenderFooter()
    {
        var primaryBrush = FindBrush("PrimaryBrush", Brushes.DodgerBlue);
        var mutedBrush = FindBrush("OutlineVariantBrush", Brushes.Gray);
        var onSurfaceBrush = FindBrush("OnSurfaceBrush", Brushes.Black);
        var onSurfaceVariantBrush = FindBrush("OnSurfaceVariantBrush", Brushes.Gray);

        if (_pendingDate.HasValue)
        {
            ReadoutDot.Fill = primaryBrush;
            ReadoutText.Text = _pendingDate.Value.ToString("yyyy-MM-dd");
            ReadoutText.FontWeight = FontWeight.SemiBold;
            ReadoutText.Foreground = onSurfaceBrush;
            ClearBtn.IsEnabled = true;
        }
        else
        {
            ReadoutDot.Fill = mutedBrush;
            ReadoutText.Text = "未选择日期";
            ReadoutText.FontWeight = FontWeight.Normal;
            ReadoutText.Foreground = onSurfaceVariantBrush;
            ClearBtn.IsEnabled = false;
        }
    }

    private void RenderDays()
    {
        DaysGrid.Children.Clear();
        var today = DateTime.Now.Date;
        var firstDay = new DateTime(_viewYear, _viewMonth, 1);
        // Convert Sunday=0..Saturday=6 to Monday=0..Sunday=6
        var startOffset = ((int)firstDay.DayOfWeek + 6) % 7;
        var gridStart = firstDay.AddDays(-startOffset);
        var primaryBrush = FindBrush("PrimaryBrush", Brushes.DodgerBlue);

        for (var i = 0; i < 42; i++)
        {
            var cellDate = gridStart.AddDays(i);
            var isOutside = cellDate.Month != _viewMonth;
            var isToday = cellDate == today;
            var isSelected = _pendingDate.HasValue && _pendingDate.Value == cellDate;

            var cellContent = new Grid();
            cellContent.Children.Add(new TextBlock
            {
                Text = cellDate.Day.ToString(),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });

            if (isToday)
            {
                cellContent.Children.Add(new Ellipse
                {
                    Width = 4,
                    Height = 4,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 4),
                    Fill = isSelected
                        ? new SolidColorBrush(Color.FromArgb(217, 255, 255, 255))
                        : primaryBrush
                });
            }

            var btn = new Button
            {
                Content = cellContent
            };
            btn.Classes.Add("cal-day");
            if (isOutside) btn.Classes.Add("outside");
            if (isToday) btn.Classes.Add("today");
            if (isSelected) btn.Classes.Add("selected");

            var captured = cellDate;
            btn.Click += (_, _) =>
            {
                var nowTicks = Environment.TickCount64;
                var isDoubleClick = _lastDayClickDate == captured && (nowTicks - _lastDayClickTicks) <= 450;
                _lastDayClickDate = captured;
                _lastDayClickTicks = nowTicks;

                _pendingDate = captured;
                _viewYear = captured.Year;
                _viewMonth = captured.Month;

                if (isDoubleClick)
                {
                    _lastDayClickDate = null;
                    SelectedDate = _pendingDate;
                    CalendarPopup.IsOpen = false;
                    return;
                }

                RenderCalendar();
            };

            DaysGrid.Children.Add(btn);
        }
    }

    private void RenderMonths()
    {
        MonthsGrid.Children.Clear();
        var today = DateTime.Now.Date;

        for (var m = 1; m <= 12; m++)
        {
            var isCurrentMonth = _viewYear == today.Year && m == today.Month;
            var isActiveMonth = m == _viewMonth;

            var btn = new Button
            {
                Content = $"{m}月"
            };
            btn.Classes.Add("cal-month");
            if (isActiveMonth)
                btn.Classes.Add("active");
            else if (isCurrentMonth)
                btn.Classes.Add("current");

            var capturedMonth = m;
            btn.Click += (_, _) =>
            {
                _viewMonth = capturedMonth;
                _isMonthMode = false;
                RenderCalendar();
            };

            MonthsGrid.Children.Add(btn);
        }
    }

    private IBrush FindBrush(string key, IBrush fallback)
    {
        if (Application.Current?.TryFindResource(key, ActualThemeVariant, out var value) == true && value is IBrush brush)
            return brush;
        return fallback;
    }
}
