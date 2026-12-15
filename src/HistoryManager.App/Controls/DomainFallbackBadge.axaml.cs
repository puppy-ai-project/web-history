using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace HistoryManager.App.Controls;

/// <summary>
/// 无站点 Favicon 时显示的首字母回退图标控件，基于整个域名通过 SHA-256 计算专属柔和配色。
/// </summary>
public partial class DomainFallbackBadge : UserControl
{
    private static readonly ConcurrentDictionary<(int Hue, bool IsDark), (IBrush Bg, IBrush Fg)> BrushCache = new();

    public static readonly StyledProperty<string?> DomainProperty =
        AvaloniaProperty.Register<DomainFallbackBadge, string?>(nameof(Domain));

    public static readonly StyledProperty<string?> InitialProperty =
        AvaloniaProperty.Register<DomainFallbackBadge, string?>(nameof(Initial));

    public string? Domain
    {
        get => GetValue(DomainProperty);
        set => SetValue(DomainProperty, value);
    }

    public string? Initial
    {
        get => GetValue(InitialProperty);
        set => SetValue(InitialProperty, value);
    }

    public DomainFallbackBadge()
    {
        InitializeComponent();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == DomainProperty || args.Property == InitialProperty)
            {
                UpdateBadgeVisual();
            }
        };
        ActualThemeVariantChanged += (_, _) => UpdateBadgeVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateBadgeVisual();
    }

    public static int ComputeHue(string? domain) => DeviceTag.ComputeHue(domain);

    public static DeviceTag.TagPalette GetPalette(string? domain) => DeviceTag.GetPalette(domain);

    private void UpdateBadgeVisual()
    {
        if (BadgeBorder is null || InitialText is null)
            return;

        var domain = Domain?.Trim();
        var initial = Initial?.Trim();
        if (string.IsNullOrEmpty(initial))
        {
            initial = !string.IsNullOrEmpty(domain)
                ? char.ToUpperInvariant(domain[0]).ToString()
                : "W";
        }

        InitialText.Text = initial;

        var hue = ComputeHue(domain);
        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        var (bg, fg) = BrushCache.GetOrAdd((hue, isDark), _ =>
        {
            var palette = GetPalette(domain);
            return (
                new SolidColorBrush(isDark ? palette.DarkBg : palette.LightBg),
                new SolidColorBrush(isDark ? palette.DarkFg : palette.LightFg));
        });

        BadgeBorder.Background = bg;
        InitialText.Foreground = fg;
    }
}
