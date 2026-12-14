using Avalonia;
using Avalonia.Controls;

namespace HistoryManager.App.Controls;

public partial class ListLoadingSkeleton : UserControl
{
    public static readonly StyledProperty<string> LoadingTextProperty =
        AvaloniaProperty.Register<ListLoadingSkeleton, string>(nameof(LoadingText), "正在加载记录…");

    public static readonly StyledProperty<bool> ShowTimeColumnProperty =
        AvaloniaProperty.Register<ListLoadingSkeleton, bool>(nameof(ShowTimeColumn), true);

    public string LoadingText
    {
        get => GetValue(LoadingTextProperty);
        set => SetValue(LoadingTextProperty, value);
    }

    public bool ShowTimeColumn
    {
        get => GetValue(ShowTimeColumnProperty);
        set => SetValue(ShowTimeColumnProperty, value);
    }

    public ListLoadingSkeleton()
    {
        InitializeComponent();
    }
}
