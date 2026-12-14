using Avalonia;
using Avalonia.Controls;

namespace HistoryManager.App.Controls;

public partial class LoadingMorePill : UserControl
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<LoadingMorePill, string>(nameof(Text), "正在加载更多…");

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public LoadingMorePill()
    {
        InitializeComponent();
    }
}
