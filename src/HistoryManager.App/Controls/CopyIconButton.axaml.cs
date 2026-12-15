using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace HistoryManager.App.Controls;

/// <summary>
/// 带复制成功视觉反馈（点击后图标切换为绿色对勾并保持 1.5 秒后自动还原）的复用复制按钮。
/// </summary>
public partial class CopyIconButton : UserControl
{
    private static readonly TimeSpan FeedbackDuration = TimeSpan.FromMilliseconds(1500);

    public static readonly StyledProperty<ICommand?> CommandProperty =
        AvaloniaProperty.Register<CopyIconButton, ICommand?>(nameof(Command));

    public static readonly StyledProperty<object?> CommandParameterProperty =
        AvaloniaProperty.Register<CopyIconButton, object?>(nameof(CommandParameter));

    public static readonly StyledProperty<string> ButtonClassesProperty =
        AvaloniaProperty.Register<CopyIconButton, string>(nameof(ButtonClasses), "inline-copy");

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<CopyIconButton, double>(nameof(IconSize), 12d);

    public static readonly StyledProperty<double> ButtonSizeProperty =
        AvaloniaProperty.Register<CopyIconButton, double>(nameof(ButtonSize), double.NaN);

    public static readonly StyledProperty<string> ToolTipTextProperty =
        AvaloniaProperty.Register<CopyIconButton, string>(nameof(ToolTipText), "复制");

    public static readonly StyledProperty<IBrush?> IconForegroundProperty =
        AvaloniaProperty.Register<CopyIconButton, IBrush?>(nameof(IconForeground));

    public static readonly DirectProperty<CopyIconButton, bool> IsCopiedProperty =
        AvaloniaProperty.RegisterDirect<CopyIconButton, bool>(nameof(IsCopied), o => o.IsCopied);

    private DispatcherTimer? _resetTimer;
    private bool _isCopied;

    public ICommand? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public object? CommandParameter
    {
        get => GetValue(CommandParameterProperty);
        set => SetValue(CommandParameterProperty, value);
    }

    public string ButtonClasses
    {
        get => GetValue(ButtonClassesProperty);
        set => SetValue(ButtonClassesProperty, value);
    }

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public double ButtonSize
    {
        get => GetValue(ButtonSizeProperty);
        set => SetValue(ButtonSizeProperty, value);
    }

    public string ToolTipText
    {
        get => GetValue(ToolTipTextProperty);
        set => SetValue(ToolTipTextProperty, value);
    }

    public IBrush? IconForeground
    {
        get => GetValue(IconForegroundProperty);
        set => SetValue(IconForegroundProperty, value);
    }

    public bool IsCopied
    {
        get => _isCopied;
        private set
        {
            if (SetAndRaise(IsCopiedProperty, ref _isCopied, value))
            {
                UpdateVisualState();
            }
        }
    }

    public CopyIconButton()
    {
        InitializeComponent();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == DataContextProperty && IsCopied)
            {
                StopTimer();
                IsCopied = false;
            }
            else if (args.Property == ButtonClassesProperty) ApplyButtonClasses();
            else if (args.Property == ButtonSizeProperty) ApplyButtonSize();
            else if (args.Property == ToolTipTextProperty) UpdateVisualState();
            else if (args.Property == IconForegroundProperty) ApplyIconForeground();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyButtonClasses();
        ApplyButtonSize();
        ApplyIconForeground();
        UpdateVisualState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopTimer();
        IsCopied = false;
    }

    public void TriggerCopy()
    {
        var cmd = Command;
        var param = CommandParameter;
        if (cmd is not null && cmd.CanExecute(param))
        {
            cmd.Execute(param);
            ShowCopiedFeedback();
        }
    }

    private void OnInnerButtonClick(object? sender, RoutedEventArgs e)
    {
        TriggerCopy();
    }

    private void ShowCopiedFeedback()
    {
        IsCopied = true;
        StopTimer();
        _resetTimer = new DispatcherTimer { Interval = FeedbackDuration };
        _resetTimer.Tick += OnResetTimerTick;
        _resetTimer.Start();
    }

    private void OnResetTimerTick(object? sender, EventArgs e)
    {
        StopTimer();
        IsCopied = false;
    }

    private void StopTimer()
    {
        if (_resetTimer is not null)
        {
            _resetTimer.Stop();
            _resetTimer.Tick -= OnResetTimerTick;
            _resetTimer = null;
        }
    }

    private void ApplyButtonClasses()
    {
        if (InnerButton is null) return;
        InnerButton.Classes.Clear();
        if (!string.IsNullOrWhiteSpace(ButtonClasses))
        {
            foreach (var cls in ButtonClasses.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                InnerButton.Classes.Add(cls);
            }
        }
    }

    private void ApplyButtonSize()
    {
        if (InnerButton is null) return;
        if (!double.IsNaN(ButtonSize) && ButtonSize > 0)
        {
            InnerButton.Width = ButtonSize;
            InnerButton.Height = ButtonSize;
            InnerButton.Padding = new Thickness(0);
        }
        else
        {
            InnerButton.ClearValue(WidthProperty);
            InnerButton.ClearValue(HeightProperty);
            InnerButton.ClearValue(PaddingProperty);
        }
    }

    private void ApplyIconForeground()
    {
        if (CopyIcon is null) return;
        if (IconForeground is not null)
            CopyIcon.Foreground = IconForeground;
        else
            CopyIcon.ClearValue(ForegroundProperty);
    }

    private void UpdateVisualState()
    {
        if (InnerButton is null || CopyIcon is null || CheckIcon is null) return;

        CopyIcon.IsVisible = !IsCopied;
        CheckIcon.IsVisible = IsCopied;
        InnerButton.Classes.Set("copied", IsCopied);

        var tip = IsCopied ? "已复制" : ToolTipText;
        ToolTip.SetTip(InnerButton, tip);
        AutomationProperties.SetName(InnerButton, ToolTipText);
    }
}
