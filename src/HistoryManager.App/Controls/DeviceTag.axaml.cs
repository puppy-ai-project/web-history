using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace HistoryManager.App.Controls;

/// <summary>
/// 按设备名称通过 SHA-256 连续色相自动生成专属柔和配色的标签控件（兼容浅色与深色主题）。
/// </summary>
public partial class DeviceTag : UserControl
{
    public readonly record struct TagPalette(
        Color LightBg, Color LightBorder, Color LightFg,
        Color DarkBg, Color DarkBorder, Color DarkFg);

    public static readonly StyledProperty<string?> DeviceNameProperty =
        AvaloniaProperty.Register<DeviceTag, string?>(nameof(DeviceName));

    public string? DeviceName
    {
        get => GetValue(DeviceNameProperty);
        set => SetValue(DeviceNameProperty, value);
    }

    public DeviceTag()
    {
        InitializeComponent();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == DeviceNameProperty)
            {
                UpdateTagVisual();
            }
        };
        ActualThemeVariantChanged += (_, _) => UpdateTagVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTagVisual();
    }

    /// <summary>
    /// 基于 SHA-256 将设备名稳定映射到 0..359 度的色相，大幅降低不同设备名配色冲突概率。
    /// </summary>
    public static int ComputeHue(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            return 215;

        var bytes = Encoding.UTF8.GetBytes(deviceName.Trim().ToLowerInvariant());
        var hash = SHA256.HashData(bytes);
        var value = BinaryPrimitives.ReadUInt32BigEndian(hash);
        return (int)(value % 360u);
    }

    public static TagPalette GetPalette(string? deviceName)
    {
        var hue = ComputeHue(deviceName);
        // 黄绿区间（45°~95°）视觉偏亮，适当压低浅色模式文字亮度以保证高对比度可读性
        var lightFgL = hue is >= 45 and <= 95 ? 0.30 : 0.36;

        return new TagPalette(
            LightBg: FromHsl(hue, 0.78, 0.93),
            LightBorder: Colors.Transparent,
            LightFg: FromHsl(hue, 0.74, lightFgL),
            DarkBg: FromHsl(hue, 0.48, 0.22),
            DarkBorder: Colors.Transparent,
            DarkFg: FromHsl(hue, 0.80, 0.78));
    }

    private static Color FromHsl(double h, double s, double l)
    {
        var c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        var x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        var m = l - c / 2.0;

        var (r1, g1, b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r1 + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((g1 + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((b1 + m) * 255), 0, 255));
    }

    private void UpdateTagVisual()
    {
        if (TagBorder is null || TagText is null)
            return;

        var name = DeviceName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            IsVisible = false;
            return;
        }

        IsVisible = true;
        TagText.Text = name;

        var palette = GetPalette(name);
        var isDark = ActualThemeVariant == ThemeVariant.Dark;

        TagBorder.Background = new SolidColorBrush(isDark ? palette.DarkBg : palette.LightBg);
        TagText.Foreground = new SolidColorBrush(isDark ? palette.DarkFg : palette.LightFg);
    }
}
