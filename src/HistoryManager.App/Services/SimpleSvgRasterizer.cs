using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SkiaSharp;

namespace HistoryManager.App.Services;

/// <summary>
/// 轻量级零额外依赖 SVG 图标光栅化器（基于 Avalonia 内置 SkiaSharp）：
/// 纯后台线程将常见 Favicon SVG（rect/circle/ellipse/line/polygon/polyline/path/g）
/// 绘制为 48x48 高清抗锯齿 PNG 字节，不阻塞 UI 线程。
/// </summary>
internal static partial class SimpleSvgRasterizer
{
    private const int OutputSize = 48;

    public static bool LooksLikeSvg(string? mediaType, ReadOnlySpan<byte> bytes)
    {
        if (!string.IsNullOrEmpty(mediaType) &&
            mediaType.Contains("svg", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (bytes.Length < 10) return false;
        var sampleLen = Math.Min(bytes.Length, 256);
        var text = System.Text.Encoding.UTF8.GetString(bytes[..sampleLen]).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        return text.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
               (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) &&
                text.Contains("<svg", StringComparison.OrdinalIgnoreCase));
    }

    public static Task<byte[]?> TryRasterizeToPngAsync(string svgXml, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(TryRasterizeToPng(svgXml));
    }

    public static byte[]? TryRasterizeToPng(string svgXml)
    {
        if (string.IsNullOrWhiteSpace(svgXml))
            return null;

        XDocument doc;
        try
        {
            doc = XDocument.Parse(svgXml, LoadOptions.None);
        }
        catch
        {
            return null;
        }

        var root = doc.Root;
        if (root is null || !root.Name.LocalName.Equals("svg", StringComparison.OrdinalIgnoreCase))
            return null;

        var viewBox = ParseViewBox(root);
        if (viewBox.Width <= 0 || viewBox.Height <= 0)
            return null;

        try
        {
            var info = new SKImageInfo(OutputSize, OutputSize, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            if (surface is null)
                return null;

            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);

            var scale = Math.Min(OutputSize / viewBox.Width, OutputSize / viewBox.Height);
            var offsetX = (OutputSize - viewBox.Width * scale) / 2f - viewBox.Left * scale;
            var offsetY = (OutputSize - viewBox.Height * scale) / 2f - viewBox.Top * scale;

            canvas.Save();
            canvas.Translate(offsetX, offsetY);
            canvas.Scale(scale, scale);

            var rootStyle = SvgStyle.Default.Merge(root);
            var drewAny = RenderChildren(canvas, root, rootStyle);
            canvas.Restore();

            if (!drewAny)
                return null;

            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data?.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static bool RenderChildren(SKCanvas canvas, XElement parent, SvgStyle inherited)
    {
        var drewAny = false;
        foreach (var el in parent.Elements())
        {
            var tag = el.Name.LocalName.ToLowerInvariant();
            var style = inherited.Merge(el);

            switch (tag)
            {
                case "g":
                case "svg":
                    if (RenderChildren(canvas, el, style)) drewAny = true;
                    break;
                case "rect":
                    if (DrawRect(canvas, el, style)) drewAny = true;
                    break;
                case "circle":
                    if (DrawCircle(canvas, el, style)) drewAny = true;
                    break;
                case "ellipse":
                    if (DrawEllipse(canvas, el, style)) drewAny = true;
                    break;
                case "line":
                    if (DrawLine(canvas, el, style)) drewAny = true;
                    break;
                case "path":
                    if (DrawPath(canvas, el, style)) drewAny = true;
                    break;
                case "polygon":
                    if (DrawPoly(canvas, el, style, closed: true)) drewAny = true;
                    break;
                case "polyline":
                    if (DrawPoly(canvas, el, style, closed: false)) drewAny = true;
                    break;
            }
        }
        return drewAny;
    }

    private static bool DrawRect(SKCanvas canvas, XElement el, SvgStyle style)
    {
        var x = GetFloat(el, "x", 0);
        var y = GetFloat(el, "y", 0);
        var w = GetFloat(el, "width", 0);
        var h = GetFloat(el, "height", 0);
        if (w <= 0 || h <= 0) return false;

        var rx = GetFloat(el, "rx", float.NaN);
        var ry = GetFloat(el, "ry", float.NaN);
        if (float.IsNaN(rx) && float.IsNaN(ry)) { rx = 0; ry = 0; }
        else if (float.IsNaN(rx)) rx = ry;
        else if (float.IsNaN(ry)) ry = rx;

        var rect = new SKRect(x, y, x + w, y + h);
        var drew = false;

        using var fill = style.CreateFillPaint();
        if (fill is not null)
        {
            if (rx > 0 || ry > 0) canvas.DrawRoundRect(rect, rx, ry, fill);
            else canvas.DrawRect(rect, fill);
            drew = true;
        }

        using var stroke = style.CreateStrokePaint();
        if (stroke is not null)
        {
            if (rx > 0 || ry > 0) canvas.DrawRoundRect(rect, rx, ry, stroke);
            else canvas.DrawRect(rect, stroke);
            drew = true;
        }

        return drew;
    }

    private static bool DrawCircle(SKCanvas canvas, XElement el, SvgStyle style)
    {
        var cx = GetFloat(el, "cx", 0);
        var cy = GetFloat(el, "cy", 0);
        var r = GetFloat(el, "r", 0);
        if (r <= 0) return false;

        var drew = false;
        using var fill = style.CreateFillPaint();
        if (fill is not null) { canvas.DrawCircle(cx, cy, r, fill); drew = true; }
        using var stroke = style.CreateStrokePaint();
        if (stroke is not null) { canvas.DrawCircle(cx, cy, r, stroke); drew = true; }
        return drew;
    }

    private static bool DrawEllipse(SKCanvas canvas, XElement el, SvgStyle style)
    {
        var cx = GetFloat(el, "cx", 0);
        var cy = GetFloat(el, "cy", 0);
        var rx = GetFloat(el, "rx", 0);
        var ry = GetFloat(el, "ry", 0);
        if (rx <= 0 || ry <= 0) return false;

        var rect = new SKRect(cx - rx, cy - ry, cx + rx, cy + ry);
        var drew = false;
        using var fill = style.CreateFillPaint();
        if (fill is not null) { canvas.DrawOval(rect, fill); drew = true; }
        using var stroke = style.CreateStrokePaint();
        if (stroke is not null) { canvas.DrawOval(rect, stroke); drew = true; }
        return drew;
    }

    private static bool DrawLine(SKCanvas canvas, XElement el, SvgStyle style)
    {
        using var stroke = style.CreateStrokePaint();
        if (stroke is null) return false;

        canvas.DrawLine(
            GetFloat(el, "x1", 0), GetFloat(el, "y1", 0),
            GetFloat(el, "x2", 0), GetFloat(el, "y2", 0),
            stroke);
        return true;
    }

    private static bool DrawPath(SKCanvas canvas, XElement el, SvgStyle style)
    {
        var d = el.Attribute("d")?.Value;
        if (string.IsNullOrWhiteSpace(d)) return false;

        using var path = SKPath.ParseSvgPathData(d);
        if (path is null) return false;

        var drew = false;
        using var fill = style.CreateFillPaint();
        if (fill is not null) { canvas.DrawPath(path, fill); drew = true; }
        using var stroke = style.CreateStrokePaint();
        if (stroke is not null) { canvas.DrawPath(path, stroke); drew = true; }
        return drew;
    }

    private static bool DrawPoly(SKCanvas canvas, XElement el, SvgStyle style, bool closed)
    {
        var raw = el.Attribute("points")?.Value;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var nums = NumberRegex().Matches(raw)
            .Select(m => float.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : (float?)null)
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToList();

        if (nums.Count < 4) return false;

        using var path = new SKPath();
        path.MoveTo(nums[0], nums[1]);
        for (var i = 2; i + 1 < nums.Count; i += 2)
        {
            path.LineTo(nums[i], nums[i + 1]);
        }
        if (closed) path.Close();

        var drew = false;
        if (closed)
        {
            using var fill = style.CreateFillPaint();
            if (fill is not null) { canvas.DrawPath(path, fill); drew = true; }
        }
        using var stroke = style.CreateStrokePaint();
        if (stroke is not null) { canvas.DrawPath(path, stroke); drew = true; }
        return drew;
    }

    private static SKRect ParseViewBox(XElement root)
    {
        var vb = root.Attribute("viewBox")?.Value;
        if (!string.IsNullOrWhiteSpace(vb))
        {
            var parts = NumberRegex().Matches(vb)
                .Select(m => float.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : (float?)null)
                .Where(v => v.HasValue)
                .Select(v => v!.Value)
                .ToList();
            if (parts.Count == 4 && parts[2] > 0 && parts[3] > 0)
                return SKRect.Create(parts[0], parts[1], parts[2], parts[3]);
        }

        var w = GetFloat(root, "width", 24);
        var h = GetFloat(root, "height", 24);
        return SKRect.Create(0, 0, w > 0 ? w : 24, h > 0 ? h : 24);
    }

    private static float GetFloat(XElement el, string attrName, float fallback)
    {
        var raw = el.Attribute(attrName)?.Value;
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var m = NumberRegex().Match(raw);
        return m.Success && float.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : fallback;
    }

    private static SKColor? ParseSvgColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("transparent", StringComparison.OrdinalIgnoreCase))
            return null;
        if (trimmed.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
            return SKColors.Black;

        if (SKColor.TryParse(trimmed, out var skParsed))
            return skParsed;

        if (Avalonia.Media.Color.TryParse(trimmed, out var avColor))
            return new SKColor(avColor.R, avColor.G, avColor.B, avColor.A);

        var rgbMatch = RgbRegex().Match(trimmed);
        if (rgbMatch.Success &&
            byte.TryParse(rgbMatch.Groups[1].Value, out var r) &&
            byte.TryParse(rgbMatch.Groups[2].Value, out var g) &&
            byte.TryParse(rgbMatch.Groups[3].Value, out var b))
        {
            return new SKColor(r, g, b);
        }

        return null;
    }

    [GeneratedRegex(@"-?\d+(?:\.\d+)?")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"^rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex RgbRegex();

    private readonly record struct SvgStyle(
        string? Fill,
        string? Stroke,
        float StrokeWidth,
        SKStrokeCap LineCap,
        SKStrokeJoin LineJoin,
        float Opacity)
    {
        public static readonly SvgStyle Default = new("#000000", null, 1f, SKStrokeCap.Butt, SKStrokeJoin.Miter, 1f);

        public SvgStyle Merge(XElement el)
        {
            var dict = ParseInlineStyle(el.Attribute("style")?.Value);
            string? Get(string name) => dict.TryGetValue(name, out var v) ? v : el.Attribute(name)?.Value;

            var fill = Get("fill") ?? Fill;
            var stroke = Get("stroke") ?? Stroke;
            var swRaw = Get("stroke-width");
            var sw = !string.IsNullOrWhiteSpace(swRaw) && float.TryParse(NumberRegex().Match(swRaw).Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSw)
                ? parsedSw
                : StrokeWidth;

            var cap = Get("stroke-linecap")?.Trim().ToLowerInvariant() switch
            {
                "round" => SKStrokeCap.Round,
                "square" => SKStrokeCap.Square,
                "butt" => SKStrokeCap.Butt,
                _ => LineCap
            };

            var join = Get("stroke-linejoin")?.Trim().ToLowerInvariant() switch
            {
                "round" => SKStrokeJoin.Round,
                "bevel" => SKStrokeJoin.Bevel,
                "miter" => SKStrokeJoin.Miter,
                _ => LineJoin
            };

            var opRaw = Get("opacity");
            var op = !string.IsNullOrWhiteSpace(opRaw) && float.TryParse(opRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedOp)
                ? Math.Clamp(Opacity * parsedOp, 0f, 1f)
                : Opacity;

            return new SvgStyle(fill, stroke, sw, cap, join, op);
        }

        public SKPaint? CreateFillPaint()
        {
            var color = ParseSvgColor(Fill);
            if (!color.HasValue) return null;
            return new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = color.Value.WithAlpha((byte)Math.Round(color.Value.Alpha * Opacity))
            };
        }

        public SKPaint? CreateStrokePaint()
        {
            var color = ParseSvgColor(Stroke);
            if (!color.HasValue || StrokeWidth <= 0) return null;
            return new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = StrokeWidth,
                StrokeCap = LineCap,
                StrokeJoin = LineJoin,
                Color = color.Value.WithAlpha((byte)Math.Round(color.Value.Alpha * Opacity))
            };
        }

        private static Dictionary<string, string> ParseInlineStyle(string? style)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(style)) return result;
            foreach (var part in style.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var idx = part.IndexOf(':');
                if (idx <= 0) continue;
                var key = part[..idx].Trim();
                var val = part[(idx + 1)..].Trim();
                if (!string.IsNullOrEmpty(key)) result[key] = val;
            }
            return result;
        }
    }
}
