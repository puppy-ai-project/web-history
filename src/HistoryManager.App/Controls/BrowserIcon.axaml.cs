using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace HistoryManager.App.Controls;

/// <summary>
/// 离线内嵌浏览器官方图标控件（从程序集内嵌资源 Assets/Browsers/*.png 加载并共享缓存）。
/// </summary>
public partial class BrowserIcon : UserControl
{
    private static readonly ConcurrentDictionary<string, Bitmap?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    public static readonly StyledProperty<string?> BrowserProperty =
        AvaloniaProperty.Register<BrowserIcon, string?>(nameof(Browser));

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<BrowserIcon, double>(nameof(IconSize), 14d);

    public static readonly StyledProperty<bool> ShowGlobeFallbackProperty =
        AvaloniaProperty.Register<BrowserIcon, bool>(nameof(ShowGlobeFallback), false);

    public string? Browser
    {
        get => GetValue(BrowserProperty);
        set => SetValue(BrowserProperty, value);
    }

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public bool ShowGlobeFallback
    {
        get => GetValue(ShowGlobeFallbackProperty);
        set => SetValue(ShowGlobeFallbackProperty, value);
    }

    public BrowserIcon()
    {
        InitializeComponent();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == BrowserProperty || args.Property == ShowGlobeFallbackProperty)
            {
                UpdateIcon();
            }
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateIcon();
    }

    public static string? NormalizeBrowserKey(string? browser)
    {
        if (string.IsNullOrWhiteSpace(browser)) return null;
        var key = browser.Trim().ToLowerInvariant();
        if (key.Contains("chrome", StringComparison.Ordinal)) return "chrome";
        if (key.Contains("edge", StringComparison.Ordinal)) return "edge";
        if (key.Contains("brave", StringComparison.Ordinal)) return "brave";
        if (key.Contains("firefox", StringComparison.Ordinal)) return "firefox";
        if (key.Contains("safari", StringComparison.Ordinal)) return "safari";
        return null;
    }

    public static string GetDisplayName(string? browser)
    {
        return NormalizeBrowserKey(browser) switch
        {
            "chrome" => "Google Chrome",
            "edge" => "Microsoft Edge",
            "brave" => "Brave",
            "firefox" => "Firefox",
            "safari" => "Safari",
            _ => string.IsNullOrWhiteSpace(browser) ? "浏览器" : browser.Trim()
        };
    }

    public static Bitmap? GetEmbeddedIcon(string? browser)
    {
        var key = NormalizeBrowserKey(browser);
        if (key is null) return null;

        return IconCache.GetOrAdd(key, static k =>
        {
            try
            {
                var asmName = typeof(BrowserIcon).Assembly.GetName().Name;
                var uri = new Uri($"avares://{asmName}/Assets/Browsers/{k}.png");
                if (!AssetLoader.Exists(uri))
                    return null;

                using var stream = AssetLoader.Open(uri);
                return new Bitmap(stream);
            }
            catch
            {
                return null;
            }
        });
    }

    private void UpdateIcon()
    {
        if (IconImage is null || GlobeFallbackIcon is null || FallbackBadge is null || FallbackText is null)
            return;

        var bitmap = GetEmbeddedIcon(Browser);
        var displayName = GetDisplayName(Browser);
        ToolTip.SetTip(this, displayName);
        AutomationProperties.SetName(this, displayName);

        if (bitmap is not null)
        {
            IconImage.Source = bitmap;
            IconImage.IsVisible = true;
            GlobeFallbackIcon.IsVisible = false;
            FallbackBadge.IsVisible = false;
        }
        else if (ShowGlobeFallback)
        {
            IconImage.Source = null;
            IconImage.IsVisible = false;
            GlobeFallbackIcon.IsVisible = true;
            FallbackBadge.IsVisible = false;
        }
        else
        {
            IconImage.Source = null;
            IconImage.IsVisible = false;
            GlobeFallbackIcon.IsVisible = false;
            FallbackText.Text = string.IsNullOrWhiteSpace(Browser) ? "?" : Browser.Trim();
            FallbackBadge.IsVisible = !string.IsNullOrWhiteSpace(Browser);
        }
    }
}
