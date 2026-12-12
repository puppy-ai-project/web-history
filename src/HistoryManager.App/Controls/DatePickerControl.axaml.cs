using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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

    private DateTime _displayMonth = new(DateTime.Now.Year, DateTime.Now.Month, 1);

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

    public DatePickerControl()
    {
        InitializeComponent();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == SelectedDateProperty || args.Property == WatermarkProperty)
            {
                RaisePropertyChanged(DisplayLabelProperty, string.Empty, DisplayLabel);
                UpdateDisplayStyle();
                if (CalendarPopup.IsOpen)
                    RebuildCalendar();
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

    private void OnTriggerClick(object? sender, RoutedEventArgs e)
    {
        var baseDate = SelectedDate ?? DateTime.Now.Date;
        _displayMonth = new DateTime(baseDate.Year, baseDate.Month, 1);
        RebuildCalendar();
        CalendarPopup.IsOpen = !CalendarPopup.IsOpen;
    }

    private void OnPrevMonthClick(object? sender, RoutedEventArgs e)
    {
        _displayMonth = _displayMonth.AddMonths(-1);
        RebuildCalendar();
    }

    private void OnNextMonthClick(object? sender, RoutedEventArgs e)
    {
        _displayMonth = _displayMonth.AddMonths(1);
        RebuildCalendar();
    }

    private void OnTodayClick(object? sender, RoutedEventArgs e)
    {
        SelectedDate = DateTime.Now.Date;
        CalendarPopup.IsOpen = false;
    }

    private void OnClearClick(object? sender, RoutedEventArgs e)
    {
        SelectedDate = null;
        CalendarPopup.IsOpen = false;
    }

    private void RebuildCalendar()
    {
        MonthTitleText.Text = $"{_displayMonth:yyyy年 M月}";
        DaysGrid.Children.Clear();

        var firstOfMonth = _displayMonth;
        var startOffset = (int)firstOfMonth.DayOfWeek; // Sunday = 0
        var gridStart = firstOfMonth.AddDays(-startOffset);
        var today = DateTime.Now.Date;

        for (var i = 0; i < 42; i++)
        {
            var date = gridStart.AddDays(i);
            var isCurrentMonth = date.Month == _displayMonth.Month;
            var isSelected = SelectedDate.HasValue && SelectedDate.Value.Date == date;
            var isToday = date == today;

            var btn = new Button
            {
                Content = date.Day.ToString(),
                Width = 32,
                Height = 32,
                Padding = new Thickness(0),
                Margin = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                FontSize = 12,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                BorderThickness = isToday && !isSelected ? new Thickness(1) : new Thickness(0),
                Opacity = isCurrentMonth ? 1.0 : 0.35
            };

            if (isSelected)
            {
                btn.Classes.Add("primary");
            }
            else
            {
                btn.Classes.Add("ghost");
                if (isToday && Application.Current?.TryFindResource("PrimaryBrush", ActualThemeVariant, out var accentObj) == true && accentObj is IBrush accent)
                {
                    btn.BorderBrush = accent;
                    btn.Foreground = accent;
                }
            }

            var capturedDate = date;
            btn.Click += (_, _) =>
            {
                SelectedDate = capturedDate;
                CalendarPopup.IsOpen = false;
            };

            DaysGrid.Children.Add(btn);
        }
    }
}
