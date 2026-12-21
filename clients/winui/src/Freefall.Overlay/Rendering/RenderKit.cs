using System.Drawing;
using System.Drawing.Text;

namespace Freefall.Overlay.Rendering;

/// <summary>Fonts (cached by family, pixel size and style), text measurement and drawing. One per
/// thread that renders; dispose it with the windows.</summary>
internal sealed class RenderKit : IDisposable
{
    static readonly Lazy<HashSet<string>> InstalledFamilies = new(() =>
    {
        using var fonts = new InstalledFontCollection();
        return fonts.Families.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    });

    static readonly string UiFamily = Pick("Segoe UI", "Tahoma", "Arial") ?? "Arial";
    static readonly string? SemiboldFamily = Pick("Segoe UI Semibold");
    static readonly string? BlackFamily = Pick("Segoe UI Black");
    static readonly string MonoFamily = Pick("Cascadia Mono", "Consolas", "Courier New") ?? "Courier New";
    static readonly string? IconFamily = Pick("Segoe Fluent Icons", "Segoe MDL2 Assets");

    readonly Dictionary<(string Family, int Size, FontStyle Style), Font> _fonts = [];
    readonly Dictionary<(Font Font, string Text), SizeF> _measured = [];
    readonly Dictionary<(int W, int H, int Radius, int Blur, int Argb), Bitmap> _shadows = [];
    readonly StringFormat _format;
    Bitmap? _measureBitmap;
    Graphics? _measuring;

    public RenderKit()
    {
        _format = (StringFormat)StringFormat.GenericTypographic.Clone();
        _format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
        _format.Trimming = StringTrimming.None;
    }

    public Theme Theme { get; set; } = Theme.Light;

    /// <summary>A Graphics for measuring text outside a frame (layout before a bitmap exists).</summary>
    public Graphics Measuring
    {
        get
        {
            if (_measuring is null)
            {
                _measureBitmap = new Bitmap(1, 1, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                _measuring = Graphics.FromImage(_measureBitmap);
                Gfx.Prepare(_measuring);
            }
            return _measuring;
        }
    }

    public static bool HasIcons => IconFamily is not null;

    static string? Pick(params string[] names) => names.FirstOrDefault(n => InstalledFamilies.Value.Contains(n));

    Font Get(string family, double px, FontStyle style)
    {
        var key = (family, (int)Math.Round(Math.Max(px, 1) * 4), style);
        if (!_fonts.TryGetValue(key, out var f))
        {
            f = new Font(family, key.Item2 / 4f, style, GraphicsUnit.Pixel);
            _fonts[key] = f;
        }
        return f;
    }

    public Font Regular(double px) => Get(UiFamily, px, FontStyle.Regular);

    public Font Italic(double px) => Get(UiFamily, px, FontStyle.Italic);

    public Font Semibold(double px) => SemiboldFamily is { } f ? Get(f, px, FontStyle.Regular) : Get(UiFamily, px, FontStyle.Bold);

    public Font SemiboldItalic(double px) => SemiboldFamily is { } f ? Get(f, px, FontStyle.Italic) : Get(UiFamily, px, FontStyle.Bold | FontStyle.Italic);

    public Font Bold(double px) => Get(UiFamily, px, FontStyle.Bold);

    public Font Black(double px) => BlackFamily is { } f ? Get(f, px, FontStyle.Regular) : Get(UiFamily, px, FontStyle.Bold);

    public Font Mono(double px, bool bold = false) => Get(MonoFamily, px, bold ? FontStyle.Bold : FontStyle.Regular);

    public Font? Icons(double px) => IconFamily is { } f ? Get(f, px, FontStyle.Regular) : null;

    /// <summary>Width (trailing spaces included) and line height of one line.</summary>
    public SizeF Measure(Graphics g, string text, Font font)
    {
        if (text.Length == 0)
        {
            return new SizeF(0, font.GetHeight(g));
        }
        if (_measured.TryGetValue((font, text), out var size))
        {
            return size;
        }
        size = g.MeasureString(text, font, PointF.Empty, _format);
        if (_measured.Count > 20_000)
        {
            _measured.Clear();
        }
        _measured[(font, text)] = size;
        return size;
    }

    public void Text(Graphics g, string text, Font font, Color color, float x, float y)
    {
        if (text.Length == 0 || color.A == 0)
        {
            return;
        }
        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, x, y, _format);
    }

    public void Text(Graphics g, string text, Font font, Brush brush, float x, float y)
    {
        if (text.Length > 0)
        {
            g.DrawString(text, font, brush, x, y, _format);
        }
    }

    /// <summary>The y to draw at so the text's capitals centre on <paramref name="midY"/>.</summary>
    public static float Top(Font font, float midY)
    {
        var fam = font.FontFamily;
        var em = fam.GetEmHeight(font.Style);
        var ascent = font.Size * fam.GetCellAscent(font.Style) / em;
        return midY + font.Size * 0.35f - ascent;
    }

    /// <summary>The y to draw a line at so its baseline sits at <paramref name="baseline"/>.</summary>
    public static float TopForBaseline(Font font, float baseline)
    {
        var fam = font.FontFamily;
        return baseline - font.Size * fam.GetCellAscent(font.Style) / fam.GetEmHeight(font.Style);
    }

    /// <summary>One line no wider than <paramref name="maxWidth"/>, ending in "…" when cut.</summary>
    public string Ellipsize(Graphics g, string text, Font font, float maxWidth)
    {
        if (Measure(g, text, font).Width <= maxWidth)
        {
            return text;
        }
        var lo = 0;
        var hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Measure(g, text[..mid].TrimEnd() + "…", font).Width <= maxWidth)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }
        if (lo > 0 && char.IsHighSurrogate(text[lo - 1]))
        {
            lo--;
        }
        return text[..lo].TrimEnd() + "…";
    }

    /// <summary>Word-wrap into lines no wider than <paramref name="maxWidth"/> (newlines kept); the last allowed line ends in "…" when cut.</summary>
    public List<string> Wrap(Graphics g, string text, Font font, float maxWidth, int maxLines = int.MaxValue)
    {
        var lines = new List<string>();
        foreach (var para in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = "";
            foreach (var word in para.Split(' '))
            {
                var next = line.Length == 0 ? word : line + " " + word;
                if (Measure(g, next, font).Width <= maxWidth)
                {
                    line = next;
                    continue;
                }
                if (line.Length > 0)
                {
                    lines.Add(line);
                }
                line = word;
                // A word longer than the line: break it.
                while (line.Length > 1 && Measure(g, line, font).Width > maxWidth)
                {
                    var cut = line.Length - 1;
                    while (cut > 1 && Measure(g, line[..cut], font).Width > maxWidth)
                    {
                        cut--;
                    }
                    lines.Add(line[..cut]);
                    line = line[cut..];
                }
            }
            lines.Add(line);
        }
        if (lines.Count > maxLines)
        {
            var kept = lines.Take(maxLines).ToList();
            kept[^1] = Ellipsize(g, kept[^1] + " " + lines[maxLines], font, maxWidth);
            if (!kept[^1].EndsWith('…'))
            {
                kept[^1] = Ellipsize(g, kept[^1] + "…", font, maxWidth);
            }
            return kept;
        }
        return lines;
    }

    /// <summary>A Segoe Fluent Icons glyph for an SF Symbol name (a few common ones), or null.</summary>
    public static string? Glyph(string? sfSymbol)
    {
        if (string.IsNullOrEmpty(sfSymbol))
        {
            return null;
        }
        var name = sfSymbol.Replace(".fill", "", StringComparison.Ordinal).Replace(".circle", "", StringComparison.Ordinal)
            .Replace(".square", "", StringComparison.Ordinal);
        return name switch
        {
            "star" => "\uE734",
            "checkmark" => "\uE73E",
            "xmark" => "\uE711",
            "exclamationmark.triangle" or "exclamationmark" => "\uE7BA",
            "info" => "\uE946",
            "questionmark" => "\uE897",
            "lightbulb" => "\uEA80",
            "magnifyingglass" => "\uE721",
            "gear" or "gearshape" => "\uE713",
            "doc.on.doc" => "\uE8C8",
            "text.bubble" or "bubble.left" or "message" => "\uE8BD",
            "lock" => "\uE72E",
            "link" => "\uE71B",
            "heart" => "\uEB51",
            "flag" => "\uE7C1",
            "bell" => "\uEA8F",
            "clock" => "\uE823",
            "trash" => "\uE74D",
            "pencil" => "\uE70F",
            "folder" => "\uE8B7",
            "house" => "\uE80F",
            "person" => "\uE77B",
            "envelope" => "\uE715",
            "cart" => "\uE7BF",
            "calendar" => "\uE787",
            "play" => "\uE768",
            "pause" => "\uE769",
            "plus" => "\uE710",
            "minus" => "\uE738",
            "arrow.right" => "\uE72A",
            "arrow.left" => "\uE72B",
            "arrow.up" => "\uE74A",
            "arrow.down" => "\uE74B",
            "hand.point.up" or "hand.tap" or "cursorarrow" => "\uE7C9",
            "keyboard" => "\uE765",
            "photo" => "\uE91B",
            "globe" => "\uE774",
            "wifi" => "\uE701",
            "bookmark" => "\uE8A4",
            "tag" => "\uE8EC",
            "sparkles" => "\uE945",
            _ => null,
        };
    }

    /// <summary>A soft shadow under a rounded rect, <paramref name="dy"/> below it. Rendered once per size
    /// and colour (a path-gradient fill is slow at high DPI) and blitted after that.</summary>
    public void Shadow(Graphics g, RectangleF rect, float radius, float blur, float dy, Color color)
    {
        if (color.A < 4 || rect.Width < 1 || rect.Height < 1)
        {
            return;
        }
        blur = Math.Max(1, MathF.Round(blur));
        var w = (int)MathF.Ceiling(rect.Width);
        var h = (int)MathF.Ceiling(rect.Height);
        // Alpha in steps of 4: a fading surface reuses a handful of shadows.
        var argb = Color.FromArgb(color.A & ~3, color).ToArgb();
        var key = (w, h, (int)MathF.Round(radius), (int)blur, argb);
        if (!_shadows.TryGetValue(key, out var bmp))
        {
            if (_shadows.Count > 48)
            {
                foreach (var old in _shadows.Values)
                {
                    old.Dispose();
                }
                _shadows.Clear();
            }
            var pad = (int)blur + 1;
            bmp = new Bitmap(w + 2 * pad, h + 2 * pad, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var sg = Graphics.FromImage(bmp))
            {
                Gfx.Prepare(sg);
                Gfx.Shadow(sg, new RectangleF(pad, pad, w, h), radius, blur, 0, Color.FromArgb(argb));
            }
            _shadows[key] = bmp;
        }
        var offset = (int)blur + 1;
        g.DrawImageUnscaled(bmp, (int)MathF.Round(rect.X) - offset, (int)MathF.Round(rect.Y + dy * 0.7f) - offset);
    }

    /// <summary>The standard floating surface: shadow, glass fill and hairline. <paramref name="bounds"/> and
    /// <paramref name="radius"/> describe the shape the shadow follows.</summary>
    public void Surface(Graphics g, System.Drawing.Drawing2D.GraphicsPath path, RectangleF bounds, float radius, float scale, double alpha = 1)
    {
        Shadow(g, bounds, radius, 9 * scale, 6 * scale, Color.FromArgb((int)(0.22 * 255 * alpha), 0, 0, 0));
        using (var fill = new SolidBrush(Gfx.Alpha(Theme.Surface, alpha)))
        {
            g.FillPath(fill, path);
        }
        using var line = new Pen(Gfx.Alpha(Theme.HairlineStrong, alpha), Math.Max(1, 0.75f * scale));
        g.DrawPath(line, path);
    }

    public void Dispose()
    {
        foreach (var f in _fonts.Values)
        {
            f.Dispose();
        }
        foreach (var b in _shadows.Values)
        {
            b.Dispose();
        }
        _shadows.Clear();
        _fonts.Clear();
        _measured.Clear();
        _format.Dispose();
        _measuring?.Dispose();
        _measureBitmap?.Dispose();
    }
}
