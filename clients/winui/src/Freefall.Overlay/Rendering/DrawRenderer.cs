using System.Drawing;
using System.Drawing.Drawing2D;
using Freefall.Overlay.Marks;

namespace Freefall.Overlay.Rendering;

internal enum DrawHitKind
{
    Shape,
    Close,
    Card,
    Copy,
    Insert,
    Dismiss,
}

/// <summary>Something clickable on the drawing layer, in global pixels.</summary>
internal readonly record struct DrawHit(string Key, DrawHitKind Kind, RectD Rect);

/// <summary>The drawings one window shows this frame.</summary>
internal sealed class DrawScene
{
    public IReadOnlyList<DrawItem> Items { get; init; } = [];

    public double Time { get; init; }

    /// <summary>The window's monitor, in global pixels (layout falls back to it).</summary>
    public RectD Bounds { get; init; }

    /// <summary>The bitmap's top-left in global pixels (the window covers only what it draws).</summary>
    public PointD Origin { get; init; }

    /// <summary>The drawing under the pointer (it shows its close button).</summary>
    public string? Hover { get; init; }

    /// <summary>The card button under the pointer.</summary>
    public (string Key, DrawHitKind Kind)? HoverButton { get; init; }
}

/// <summary>Draws shapes, ink, labels, badges, notes and the answer card (the Mac app's DrawRenderer and cards).</summary>
internal sealed class DrawRenderer(RenderKit kit)
{
    const double LabelPx = 12.5;
    const double TextPx = 15;
    const double CardPx = 12.5;
    const double AnswerPx = 13;
    const double CaptionPx = 11;
    public const double CardWidth = 260;
    public const double AnswerWidth = 380;
    public const double AnswerMaxHeight = 420;

    static readonly Color DarkInk = Color.FromArgb(0x15, 0x17, 0x1C);
    static readonly (float X, float Y)[] HaloOffsets = [(-1f, 0f), (1f, 0f), (0f, -1f), (0f, 1f), (0f, 1.5f)];

    /// <summary>Whether a window over <paramref name="bounds"/> draws <paramref name="it"/> (cards: only their own display).</summary>
    public bool Touches(DrawItem it, RectD bounds)
    {
        if (it.IsCard)
        {
            var home = it.Home is { } h ? h.Center : it.Place.Anchor;
            return bounds.Contains(home);
        }
        return bounds.Intersects(VisualBounds(it, bounds));
    }

    /// <summary>Where a drawing lays out its labels and cards: its own display's work area.</summary>
    static RectD Layout(DrawItem it, RectD fallback) => it.Home ?? fallback;

    /// <summary>Everything <paramref name="it"/> may paint (glow, label, close button, card shadow), in global pixels.</summary>
    public RectD VisualBounds(DrawItem it, RectD display)
    {
        var g = kit.Measuring;
        var s = (float)it.Scale;
        var area = Layout(it, display);
        if (it.IsCard)
        {
            var card = CardRect(g, it, display).Inflate(20 * s, 20 * s);
            if (!it.System && (it.Spec.Element is not null || it.Spec.Nums.Count > 0))
            {
                var target = it.OnElement ? it.Place.Rect : new RectD(it.Place.Anchor.X, it.Place.Anchor.Y, 0, 0);
                card = card.Union(target.Inflate(8 * s, 8 * s));
            }
            return card;
        }
        var w = LineWidth(it);
        var pad = w / 2 + 12 * s;
        var r = it.Place.Rect.Union(new RectD(it.Place.Anchor.X, it.Place.Anchor.Y, 0, 0)).Inflate(pad, pad);
        if (it.Place.Points.Count > 0)
        {
            var head = (11 + (it.Spec.Width ?? 3.5) * 1.6) * s;
            r = r.Union(RectD.Bounding(it.Place.Points).Inflate(pad + head, pad + head));
            if (it.Spec.Shape == DrawShape.Arrow && it.Place.Points.Count >= 2 &&
                DrawGeometry.ArrowControl(it.Place.Points[0], it.Place.Points[^1], it.Spec.Straight, s) is { } c)
            {
                r = r.Union(new RectD(c.X, c.Y, 0, 0).Inflate(pad, pad));
            }
        }
        r = r.Union(DrawGeometry.CloseRect(it.Spec.Shape, it.Place, s).Inflate(6 * s, 6 * s));
        var text = it.Spec.Text ?? "";
        switch (it.Spec.Shape)
        {
            case DrawShape.Step:
                r = r.Union(new RectD(it.Place.Anchor.X - 22 * s, it.Place.Anchor.Y - 22 * s, 44 * s, 44 * s));
                if (text.Length > 0)
                {
                    var at = DrawGeometry.LabelAnchor(DrawShape.Step, it.Place, PillSize(g, text, null, s), area, s);
                    r = r.Union(DrawGeometry.LabelRect(at.Offset(it.Spec.Icon is null ? 0 : 9 * s, 0), PillSize(g, text, it.Spec.Icon, s)).Inflate(8 * s, 8 * s));
                }
                break;
            case DrawShape.Label:
                r = r.Union(DrawGeometry.LabelRect(it.Place.Anchor, PillSize(g, text, it.Spec.Icon, s)).Inflate(8 * s, 8 * s));
                break;
            case DrawShape.Text:
                {
                    var size = kit.Measure(g, text, kit.Semibold(TextPx * s));
                    r = r.Union(new RectD(it.Place.Anchor.X, it.Place.Anchor.Y - size.Height / 2, size.Width + 18 * s, size.Height).Inflate(8 * s, 8 * s));
                    break;
                }
            default:
                if (text.Length > 0)
                {
                    var size = PillSize(g, text, null, s);
                    r = r.Union(DrawGeometry.LabelRect(DrawGeometry.LabelAnchor(it.Spec.Shape, it.Place, size, area, s), size).Inflate(8 * s, 8 * s));
                }
                break;
        }
        return r;
    }

    public List<DrawHit> Render(Graphics g, DrawScene scene)
    {
        var hits = new List<DrawHit>();
        var state = g.Save();
        g.TranslateTransform((float)-scene.Origin.X, (float)-scene.Origin.Y);
        foreach (var it in scene.Items.Where(i => !i.IsCard))
        {
            DrawShapeItem(g, it, scene, hits);
        }
        foreach (var it in scene.Items.Where(i => i.IsCard))
        {
            DrawCard(g, it, scene, hits);
        }
        g.Restore(state);
        return hits;
    }

    // ------------------------------------------------------------ shapes

    static double DefaultWidth(DrawShape s) => s switch
    {
        DrawShape.Marker => 16,
        DrawShape.Arrow or DrawShape.Stroke or DrawShape.Pen => 3.5,
        _ => 3,
    };

    public static double LineWidth(DrawItem it) => (it.Spec.Width ?? DefaultWidth(it.Spec.Shape)) * it.Scale;

    void DrawShapeItem(Graphics g, DrawItem it, DrawScene scene, List<DrawHit> hits)
    {
        var alpha = it.Opacity(scene.Time);
        if (alpha <= 0.002)
        {
            return;
        }
        var k = it.Progress(scene.Time);
        var color = DrawColor.Resolve(it.Spec.Color);
        var s = (float)it.Scale;
        switch (it.Spec.Shape)
        {
            case DrawShape.Step:
                Badge(g, it, scene, k, alpha, color, hits);
                break;
            case DrawShape.Label:
                hits.Add(new DrawHit(it.Key, DrawHitKind.Shape, Pill(g, it.Spec.Text ?? "", it.Spec.Icon, it.Place.Anchor, color, s, alpha)));
                break;
            case DrawShape.Text:
                hits.Add(new DrawHit(it.Key, DrawHitKind.Shape, TextMark(g, it.Spec.Text ?? "", it.Place.Anchor, color, s, alpha)));
                break;
            default:
                Stroked(g, it, scene, k, alpha, color, hits);
                break;
        }
        if (scene.Hover == it.Key)
        {
            var r = DrawGeometry.CloseRect(it.Spec.Shape, it.Place, s);
            CloseButton(g, Gfx.F(r), (float)s);
            hits.Add(new DrawHit(it.Key, DrawHitKind.Close, r.Inflate(3 * s, 3 * s)));
        }
    }

    void Stroked(Graphics g, DrawItem it, DrawScene scene, double k, double alpha, Color color, List<DrawHit> hits)
    {
        var s = (float)it.Scale;
        var w = (float)LineWidth(it);
        if (it.Style == InkStyle.Dashed)
        {
            using var path = Gfx.RoundedRect(Gfx.F(it.Place.Rect), 6 * s);
            using var dashed = new Pen(Gfx.Alpha(color, alpha), 2 * s) { DashPattern = [3f, 2f], LineJoin = LineJoin.Round };
            g.DrawPath(dashed, path);
            return;
        }
        if (DrawGeometry.Outline(it.Spec, it.Place, s) is not { } outline)
        {
            return;
        }
        var pts = Gfx.Points(Polyline.Trim(outline.Points, k));
        if (pts.Length < 2)
        {
            return;
        }
        var closed = outline.Closed && k >= 1;
        void Line(Color c, float width)
        {
            using var pen = Gfx.RoundPen(c, width);
            if (closed)
            {
                g.DrawPolygon(pen, pts);
            }
            else
            {
                g.DrawLines(pen, pts);
            }
        }
        if (it.Spec.Shape == DrawShape.Marker)
        {
            Line(Gfx.Alpha(color, 0.38 * alpha), w);
            return;
        }
        // Soft glow, a dark halo for light backgrounds, then the ink.
        Line(Gfx.Alpha(color, 0.14 * alpha), w + 10 * s);
        Line(Gfx.Alpha(color, 0.26 * alpha), w + 5 * s);
        Line(Color.FromArgb((int)(0.28 * 255 * alpha), 0, 0, 0), w + 2.5f * s);
        Line(Gfx.Alpha(color, alpha), w);
        if (it.Spec.Shape is DrawShape.Box or DrawShape.Highlight && k >= 1)
        {
            using var fill = new SolidBrush(Gfx.Alpha(color, 0.08 * alpha));
            g.FillPolygon(fill, Gfx.Points(outline.Points));
        }
        if (it.Spec.Shape == DrawShape.Arrow && k > 0.8 && it.Place.Points.Count >= 2)
        {
            var a = it.Place.Points[0];
            var b = it.Place.Points[^1];
            var head = alpha * Math.Min(1, (k - 0.8) / 0.2);
            var control = DrawGeometry.ArrowControl(a, b, it.Spec.Straight, s);
            var angle = DrawGeometry.HeadAngle(a, b, control);
            var size = (11 + (it.Spec.Width ?? 3.5) * 1.6) * s;
            var (l, r) = DrawGeometry.HeadCorners(b, angle, size);
            PointF[] tri = [Gfx.F(b), Gfx.F(l), Gfx.F(r)];
            using (var halo = new Pen(Color.FromArgb((int)(0.28 * 255 * head), 0, 0, 0), 2.5f * s) { LineJoin = LineJoin.Round })
            {
                g.DrawPolygon(halo, tri);
            }
            using var fill = new SolidBrush(Gfx.Alpha(color, head));
            g.FillPolygon(fill, tri);
        }
        if (it.Spec.Text is { Length: > 0 } label && k > 0.6)
        {
            var la = alpha * Math.Min(1, (k - 0.6) / 0.4);
            var size = PillSize(g, label, null, s);
            var anchor = DrawGeometry.LabelAnchor(it.Spec.Shape, it.Place, size, Layout(it, scene.Bounds), s);
            hits.Add(new DrawHit(it.Key, DrawHitKind.Shape, Pill(g, label, null, anchor, color, s, la)));
        }
    }

    void Badge(Graphics g, DrawItem it, DrawScene scene, double k, double alpha, Color color, List<DrawHit> hits)
    {
        var s = (float)it.Scale;
        var p = it.Place.Anchor;
        // A small pop: 0.6 -> 1.08 -> 1.
        var pop = k < 0.7 ? 0.6 + 0.48 * k / 0.7 : 1.08 - 0.08 * (k - 0.7) / 0.3;
        var d = (float)(26 * s * pop);
        var r = new RectangleF((float)p.X - d / 2, (float)p.Y - d / 2, d, d);
        using (var circle = new GraphicsPath())
        {
            circle.AddEllipse(r);
            kit.Shadow(g, r, d / 2, 4 * s, 2 * s, Color.FromArgb((int)(0.3 * 255 * alpha), 0, 0, 0));
            using var fill = new SolidBrush(Gfx.Alpha(color, alpha));
            g.FillPath(fill, circle);
            using var ring = new Pen(Color.FromArgb((int)(255 * alpha), 255, 255, 255), 2 * s);
            g.DrawPath(ring, circle);
        }
        var font = kit.Bold(13 * s * pop);
        var n = (it.Spec.Step ?? 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var nw = kit.Measure(g, n, font).Width;
        var fg = Gfx.Luminance(color) > 0.72 ? DarkInk : Color.White;
        kit.Text(g, n, font, Gfx.Alpha(fg, alpha), (float)p.X - nw / 2, RenderKit.Top(font, (float)p.Y));
        hits.Add(new DrawHit(it.Key, DrawHitKind.Shape, new RectD(p.X - 13 * s, p.Y - 13 * s, 26 * s, 26 * s)));
        if (it.Spec.Text is { Length: > 0 } label && k > 0.5)
        {
            var at = DrawGeometry.LabelAnchor(DrawShape.Step, it.Place, PillSize(g, label, null, s), Layout(it, scene.Bounds), s);
            if (it.Spec.Icon is not null)
            {
                at = at.Offset(9 * s, 0);
            }
            hits.Add(new DrawHit(it.Key, DrawHitKind.Shape, Pill(g, label, it.Spec.Icon, at, color, s, alpha)));
        }
    }

    SizeD PillSize(Graphics g, string text, string? icon, float s)
    {
        var font = kit.Semibold(LabelPx * s);
        var t = kit.Measure(g, text, font);
        var hasIcon = RenderKit.Glyph(icon) is not null && RenderKit.HasIcons;
        return new SizeD(t.Width + 20 * s + 18 * s + (hasIcon ? 18 * s : 0), Math.Max(22 * s, t.Height + 6 * s));
    }

    /// <summary>A label pill, its top centred under <paramref name="anchor"/>. Returns its rect.</summary>
    RectD Pill(Graphics g, string text, string? icon, PointD anchor, Color color, float s, double alpha)
    {
        if (text.Length == 0)
        {
            return default;
        }
        var size = PillSize(g, text, icon, s);
        var rect = DrawGeometry.LabelRect(anchor, size);
        var r = Gfx.F(rect);
        using (var shape = Gfx.Capsule(r))
        {
            kit.Shadow(g, r, r.Height / 2, 4 * s, 2 * s, Color.FromArgb((int)(0.25 * 255 * alpha), 0, 0, 0));
            using var fill = new SolidBrush(Gfx.Alpha(color, alpha));
            g.FillPath(fill, shape);
            using var border = new Pen(Color.FromArgb((int)(0.85 * 255 * alpha), 255, 255, 255), Math.Max(1, s));
            g.DrawPath(border, shape);
        }
        var fg = Gfx.Luminance(color) > 0.72 ? DarkInk : Color.White;
        var midY = r.Y + r.Height / 2;
        var x = r.X + 8 * s;
        Mark(g, new PointF(x + 7 * s, midY), Gfx.Alpha(fg, alpha), Gfx.Alpha(color, alpha), s);
        x += 20 * s;
        if (RenderKit.Glyph(icon) is { } glyph && kit.Icons(13 * s) is { } icons)
        {
            kit.Text(g, glyph, icons, Gfx.Alpha(fg, alpha), x, RenderKit.Top(icons, midY) + 1.5f * s);
            x += 18 * s;
        }
        var font = kit.Semibold(LabelPx * s);
        kit.Text(g, text, font, Gfx.Alpha(fg, alpha), x, RenderKit.Top(font, midY));
        return rect;
    }

    /// <summary>Plain coloured text after the Freefall mark, with a dark halo. Returns its rect.</summary>
    RectD TextMark(Graphics g, string text, PointD p, Color color, float s, double alpha)
    {
        var font = kit.Semibold(TextPx * s);
        var size = kit.Measure(g, text, font);
        var mid = (float)p.Y;
        Mark(g, new PointF((float)p.X + 7 * s, mid), Gfx.Alpha(color, alpha), Color.FromArgb((int)(255 * alpha), 255, 255, 255), s);
        var x = (float)p.X + 18 * s;
        var y = RenderKit.Top(font, mid);
        var halo = Color.FromArgb((int)(0.14 * 255 * alpha), 0, 0, 0);
        foreach (var (dx, dy) in HaloOffsets)
        {
            kit.Text(g, text, font, halo, x + dx * s, y + dy * s);
        }
        kit.Text(g, text, font, Gfx.Alpha(color, alpha), x, y);
        return new RectD(p.X, p.Y - size.Height / 2, size.Width + 18 * s, size.Height);
    }

    /// <summary>The Freefall mark: a small disc with an "F", on every drawn word so none passes for another app's.</summary>
    void Mark(Graphics g, PointF c, Color disc, Color ink, float s)
    {
        var d = 14 * s;
        using (var b = new SolidBrush(disc))
        {
            g.FillEllipse(b, c.X - d / 2, c.Y - d / 2, d, d);
        }
        var font = kit.Black(9.5 * s);
        var w = kit.Measure(g, "F", font).Width;
        kit.Text(g, "F", font, ink, c.X - w / 2 + 0.2f * s, RenderKit.Top(font, c.Y));
    }

    void CloseButton(Graphics g, RectangleF r, float s)
    {
        var th = kit.Theme;
        using (var circle = new GraphicsPath())
        {
            circle.AddEllipse(r);
            kit.Shadow(g, r, r.Width / 2, 3 * s, 1 * s, Color.FromArgb(77, 0, 0, 0));
            using var fill = new SolidBrush(Color.FromArgb(242, th.Surface));
            g.FillPath(fill, circle);
            using var line = new Pen(th.HairlineStrong, Math.Max(1, 0.5f * s));
            g.DrawPath(line, circle);
        }
        var i = RectangleF.Inflate(r, -5.5f * s, -5.5f * s);
        Gfx.Cross(g, i, Gfx.Alpha(th.Ink, 0.8), 1.6f * s);
    }

    // ------------------------------------------------------------ cards

    /// <summary>Where a card or answer sits (global pixels) and its size.</summary>
    public RectD CardRect(Graphics g, DrawItem it, RectD display)
    {
        var s = it.Scale;
        var area = it.Home ?? display;
        if (it.Spec.Shape == DrawShape.Answer)
        {
            var size = new SizeD(AnswerWidth * s, Math.Min(AnswerMaxHeight * s, AnswerHeader(s) + AnswerBody(g, it, 0, 0, false, 1)));
            RectD? target = it.Spec.Nums.Count == 0 && it.Spec.Element is null && !it.OnElement ? null
                : it.OnElement ? it.Place.Rect : new RectD(it.Place.Anchor.X, it.Place.Anchor.Y, 0, 0);
            return DrawGeometry.PlaceCard(size, target, area, s);
        }
        var note = NoteSize(g, it);
        var a = it.Place.Anchor;
        return DrawGeometry.PlaceCard(note, new RectD(a.X, a.Y, 0, 0).Inflate(1, 1), area, s, 8, 8);
    }

    void DrawCard(Graphics g, DrawItem it, DrawScene scene, List<DrawHit> hits)
    {
        var alpha = it.Opacity(scene.Time);
        if (alpha <= 0.002)
        {
            return;
        }
        var rect = CardRect(g, it, scene.Bounds);
        var color = DrawColor.Resolve(it.Spec.Color);
        var s = (float)it.Scale;
        if (!it.System && (it.Spec.Element is not null || it.Spec.Nums.Count > 0))
        {
            Connector(g, it, rect, color, alpha, s);
        }
        // A short settle: 0.96 -> 1.
        var k = it.Progress(scene.Time);
        var grow = 0.96 + 0.04 * k;
        var st = g.Save();
        g.TranslateTransform((float)rect.X, (float)rect.Y);
        g.ScaleTransform((float)grow, (float)grow);
        if (it.Spec.Shape == DrawShape.Answer)
        {
            AnswerCard(g, it, rect, color, alpha, scene, hits);
        }
        else
        {
            NoteCard(g, it, rect, color, alpha);
            hits.Add(new DrawHit(it.Key, DrawHitKind.Card, rect));
        }
        g.Restore(st);
    }

    static void Connector(Graphics g, DrawItem it, RectD card, Color color, double alpha, float s)
    {
        var target = it.OnElement ? it.Place.Rect : new RectD(it.Place.Anchor.X, it.Place.Anchor.Y, 0, 0);
        var from = DrawGeometry.EdgePoint(card, target.Center, card.Center);
        var to = DrawGeometry.EdgePoint(target.Inflate(4 * s, 4 * s), from, target.Center);
        if (from.DistanceTo(to) <= 12 * s)
        {
            return;
        }
        using (var pen = new Pen(Gfx.Alpha(color, 0.8 * alpha), 1.5f * s) { DashPattern = [2.7f, 2.7f], DashCap = DashCap.Round })
        {
            g.DrawLine(pen, Gfx.F(from), Gfx.F(to));
        }
        using var dot = new SolidBrush(Gfx.Alpha(color, 0.8 * alpha));
        g.FillEllipse(dot, (float)to.X - 3 * s, (float)to.Y - 3 * s, 6 * s, 6 * s);
    }

    SizeD NoteSize(Graphics g, DrawItem it)
    {
        var s = (float)it.Scale;
        var font = kit.Regular(CardPx * s);
        var extra = 36 * s;
        var lines = kit.Wrap(g, it.Spec.Text ?? "", font, (float)(CardWidth * s) - extra);
        var width = lines.Count == 0 ? 0 : lines.Max(l => kit.Measure(g, l, font).Width);
        var h = lines.Count * font.GetHeight(g);
        return new SizeD(Math.Min((CardWidth + 20) * s, Math.Max(120 * s, width + extra)), h + 22 * s + 20 * s);
    }

    /// <summary>A short glass note headed "Freefall" (so it never passes for a system alert), at (0, 0).</summary>
    void NoteCard(Graphics g, DrawItem it, RectD rect, Color accent, double alpha)
    {
        var th = kit.Theme;
        var s = (float)it.Scale;
        var r = new RectangleF(0, 0, (float)rect.W, (float)rect.H);
        using (var path = Gfx.RoundedRect(r, 10 * s))
        {
            kit.Surface(g, path, r, 10 * s, s, alpha);
        }
        using (var bar = Gfx.RoundedRect(new RectangleF(4 * s, 8 * s, 3 * s, r.Height - 16 * s), 1.5f * s))
        using (var barBrush = new SolidBrush(Gfx.Alpha(accent, alpha)))
        {
            g.FillPath(barBrush, bar);
        }
        Header(g, it.Spec.Icon, accent, 14 * s, 11 * s + 8 * s, s, alpha);
        var font = kit.Regular(CardPx * s);
        var y = 11 * s + 20 * s;
        var lineH = font.GetHeight(g);
        foreach (var line in kit.Wrap(g, it.Spec.Text ?? "", font, (float)(CardWidth * s) - 36 * s))
        {
            kit.Text(g, line, font, Gfx.Alpha(th.Ink, alpha), 14 * s, y);
            y += lineH;
        }
    }

    /// <summary>The header row: the icon (accent) and "Freefall", vertically centred on <paramref name="midY"/>.</summary>
    void Header(Graphics g, string? icon, Color accent, float x, float midY, float s, double alpha)
    {
        if (kit.Icons(12 * s) is { } icons)
        {
            var glyph = RenderKit.Glyph(icon) ?? "\uE8BD";
            kit.Text(g, glyph, icons, Gfx.Alpha(accent, alpha), x, RenderKit.Top(icons, midY) + 1.5f * s);
            x += 18 * s;
        }
        var caption = kit.Semibold(CaptionPx * s);
        kit.Text(g, "Freefall", caption, Gfx.Alpha(kit.Theme.Ink2, alpha), x, RenderKit.Top(caption, midY));
    }

    static float AnswerHeader(double s) => (float)(36 * s);

    /// <summary>The written answer with Copy, Insert and Dismiss; long answers scroll. Drawn at (0, 0).</summary>
    void AnswerCard(Graphics g, DrawItem it, RectD rect, Color accent, double alpha, DrawScene scene, List<DrawHit> hits)
    {
        var th = kit.Theme;
        var s = (float)it.Scale;
        var r = new RectangleF(0, 0, (float)rect.W, (float)rect.H);
        using (var path = Gfx.RoundedRect(r, 14 * s))
        {
            kit.Surface(g, path, r, 14 * s, s, alpha);
        }
        hits.Add(new DrawHit(it.Key, DrawHitKind.Card, rect));
        var headerMid = 10 * s + 11 * s;
        Header(g, it.Spec.Icon, accent, 14 * s, headerMid, s, alpha);

        // Buttons, right to left: Dismiss, Insert (not on Freefall's own notices), Copy.
        var x = r.Width - 14 * s;
        var dismiss = new RectangleF(x - 22 * s, headerMid - 11 * s, 22 * s, 22 * s);
        CardButton(g, it, dismiss, null, DrawHitKind.Dismiss, scene, alpha);
        hits.Add(new DrawHit(it.Key, DrawHitKind.Dismiss, Gfx.D(dismiss).Offset(rect.X, rect.Y)));
        x = dismiss.X - 6 * s;
        var caption = kit.Semibold(CaptionPx * s);
        if (!it.System)
        {
            var iw = kit.Measure(g, "Insert", caption).Width + 16 * s;
            var insert = new RectangleF(x - iw, headerMid - 11 * s, iw, 22 * s);
            CardButton(g, it, insert, "Insert", DrawHitKind.Insert, scene, alpha);
            hits.Add(new DrawHit(it.Key, DrawHitKind.Insert, Gfx.D(insert).Offset(rect.X, rect.Y)));
            x = insert.X - 6 * s;
        }
        var copied = it.CopiedAt is double c && scene.Time - c < 1.5;
        var copyText = copied ? "Copied" : "Copy";
        var cw = kit.Measure(g, copyText, caption).Width + 16 * s;
        var copy = new RectangleF(x - cw, headerMid - 11 * s, cw, 22 * s);
        CardButton(g, it, copy, copyText, DrawHitKind.Copy, scene, alpha);
        hits.Add(new DrawHit(it.Key, DrawHitKind.Copy, Gfx.D(copy).Offset(rect.X, rect.Y)));

        // The body, clipped below the header and scrolled.
        var top = AnswerHeader(s);
        var viewport = new RectangleF(0, top, r.Width, r.Height - top);
        var content = AnswerBody(g, it, 0, 0, false, alpha);
        var maxScroll = Math.Max(0, content - viewport.Height);
        it.Scroll = Math.Clamp(it.Scroll, 0, maxScroll);
        var clip = g.Clip;
        g.SetClip(viewport, CombineMode.Intersect);
        AnswerBody(g, it, 0, top - (float)it.Scroll, true, alpha);
        g.Clip = clip;
        clip.Dispose();
        if (maxScroll > 0)
        {
            var barH = Math.Max(24 * s, viewport.Height * viewport.Height / content);
            var barY = viewport.Y + (float)(it.Scroll / maxScroll) * (viewport.Height - barH - 8 * s) + 4 * s;
            using var bar = Gfx.RoundedRect(new RectangleF(r.Width - 7 * s, barY, 3 * s, barH), 1.5f * s);
            using var barBrush = new SolidBrush(Gfx.Alpha(th.Ink, 0.22 * alpha));
            g.FillPath(barBrush, bar);
        }
    }

    void CardButton(Graphics g, DrawItem it, RectangleF r, string? title, DrawHitKind kind, DrawScene scene, double alpha)
    {
        var th = kit.Theme;
        var s = (float)it.Scale;
        var hover = scene.HoverButton is { } hb && hb.Key == it.Key && hb.Kind == kind;
        using (var path = Gfx.Capsule(r))
        using (var fill = new SolidBrush(Gfx.Alpha(th.Ink, (hover ? 0.12 : 0.06) * alpha)))
        {
            g.FillPath(fill, path);
        }
        var mid = r.Y + r.Height / 2;
        if (title is null)
        {
            Gfx.Cross(g, RectangleF.Inflate(r, -7.5f * s, -7.5f * s), Gfx.Alpha(th.Ink2, alpha), 1.5f * s);
            return;
        }
        var caption = kit.Semibold(CaptionPx * s);
        kit.Text(g, title, caption, Gfx.Alpha(th.Ink2, alpha), r.X + 8 * s, RenderKit.Top(caption, mid));
    }

    /// <summary>Lays out (and with <paramref name="draw"/> draws) the answer's blocks from (x, y); returns their height.</summary>
    float AnswerBody(Graphics g, DrawItem it, float x, float y, bool draw, double alpha)
    {
        var th = kit.Theme;
        var s = (float)it.Scale;
        var accent = DrawColor.Resolve(it.Spec.Color);
        var inner = (float)(AnswerWidth * s) - 28 * s;
        var left = x + 14 * s;
        var start = y;
        y += 4 * s;
        var first = true;
        foreach (var block in AnswerBlock.Parse(it.Spec.Text ?? ""))
        {
            if (!first)
            {
                y += 8 * s;
            }
            first = false;
            switch (block.Kind)
            {
                case AnswerBlockKind.Heading:
                    y += 2 * s;
                    y += Rich(g, block.Text, block.Level == 1 ? 15 * s : 13.5f * s, true, left, y, inner, Gfx.Alpha(th.Ink, alpha), draw);
                    break;
                case AnswerBlockKind.Paragraph:
                    y += Rich(g, block.Text, (float)(AnswerPx * s), false, left, y, inner, Gfx.Alpha(th.Ink, alpha), draw);
                    break;
                case AnswerBlockKind.Bullet:
                    {
                        var lineH = kit.Regular(AnswerPx * s).GetHeight(g);
                        if (draw)
                        {
                            using var dot = new SolidBrush(Gfx.Alpha(accent, alpha));
                            g.FillEllipse(dot, left + 1 * s, y + lineH / 2 - 2.5f * s, 5 * s, 5 * s);
                        }
                        y += Rich(g, block.Text, (float)(AnswerPx * s), false, left + 13 * s, y, inner - 13 * s, Gfx.Alpha(th.Ink, alpha), draw);
                        break;
                    }
                case AnswerBlockKind.Numbered:
                    {
                        var lineH = kit.Regular(AnswerPx * s).GetHeight(g);
                        if (draw)
                        {
                            var badge = new RectangleF(left, y + lineH / 2 - 9 * s, 18 * s, 18 * s);
                            using (var b = new SolidBrush(Gfx.Alpha(accent, alpha)))
                            {
                                g.FillEllipse(b, badge);
                            }
                            var nf = kit.Bold(11 * s);
                            var n = block.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            var nw = kit.Measure(g, n, nf).Width;
                            kit.Text(g, n, nf, Color.FromArgb((int)(255 * alpha), 255, 255, 255), badge.X + 9 * s - nw / 2,
                                RenderKit.Top(nf, badge.Y + 9 * s));
                        }
                        y += Math.Max(18 * s, Rich(g, block.Text, (float)(AnswerPx * s), false, left + 25 * s, y, inner - 25 * s, Gfx.Alpha(th.Ink, alpha), draw));
                        break;
                    }
                case AnswerBlockKind.Code:
                    {
                        var mono = kit.Mono(11.5 * s);
                        var lines = block.Text.Split('\n').SelectMany(l => kit.Wrap(g, l.Replace("\t", "    ", StringComparison.Ordinal), mono, inner - 16 * s)).ToList();
                        var lineH = mono.GetHeight(g);
                        var h = lines.Count * lineH + 16 * s;
                        if (draw)
                        {
                            using (var bg = Gfx.RoundedRect(new RectangleF(left, y, inner, h), 6 * s))
                            using (var bgBrush = new SolidBrush(Gfx.Alpha(th.SurfaceSunken, alpha)))
                            {
                                g.FillPath(bgBrush, bg);
                            }
                            var ly = y + 8 * s;
                            foreach (var line in lines)
                            {
                                kit.Text(g, line, mono, Gfx.Alpha(th.Ink, alpha), left + 8 * s, ly);
                                ly += lineH;
                            }
                        }
                        y += h;
                        break;
                    }
                case AnswerBlockKind.Rule:
                    if (draw)
                    {
                        using var rule = new SolidBrush(Gfx.Alpha(th.HairlineStrong, alpha));
                        g.FillRectangle(rule, left, y + 3 * s, inner, Math.Max(1, 0.75f * s));
                    }
                    y += 7 * s;
                    break;
            }
        }
        return y - start + 14 * s;
    }

    /// <summary>Inline Markdown wrapped to <paramref name="width"/> from (x, y); returns its height.</summary>
    float Rich(Graphics g, string text, float px, bool strong, float x, float y, float width, Color color, bool draw)
    {
        Font FontFor(RunStyle st)
        {
            if (st.HasFlag(RunStyle.Code))
            {
                return kit.Mono(px * 0.9);
            }
            var bold = strong || st.HasFlag(RunStyle.Bold);
            var italic = st.HasFlag(RunStyle.Italic);
            if (st.HasFlag(RunStyle.Bold))
            {
                return italic ? kit.SemiboldItalic(px) : kit.Bold(px);
            }
            return (bold, italic) switch
            {
                (true, true) => kit.SemiboldItalic(px),
                (true, false) => kit.Semibold(px),
                (false, true) => kit.Italic(px),
                _ => kit.Regular(px),
            };
        }
        var baseFont = kit.Regular(px);
        var lineH = baseFont.GetHeight(g);
        var baseAscent = baseFont.Size * baseFont.FontFamily.GetCellAscent(FontStyle.Regular) / baseFont.FontFamily.GetEmHeight(FontStyle.Regular);
        float cx = 0;
        var lines = 1;
        var pendingSpace = false;
        foreach (var run in InlineMarkdown.Parse(text))
        {
            var font = FontFor(run.Style);
            var spaceW = kit.Measure(g, " ", font).Width;
            var words = run.Text.Split(' ');
            for (var wi = 0; wi < words.Length; wi++)
            {
                if (wi > 0)
                {
                    pendingSpace = true;
                }
                var word = words[wi];
                if (word.Length == 0)
                {
                    continue;
                }
                var w = kit.Measure(g, word, font).Width;
                var lead = pendingSpace && cx > 0 ? spaceW : 0;
                if (cx > 0 && cx + lead + w > width)
                {
                    lines++;
                    cx = 0;
                    lead = 0;
                }
                var pieces = new List<string> { word };
                if (w > width)
                {
                    // A word longer than the line: break it where it fills the line.
                    pieces = kit.Wrap(g, word, font, width);
                }
                for (var i = 0; i < pieces.Count; i++)
                {
                    if (i > 0)
                    {
                        lines++;
                        cx = 0;
                        lead = 0;
                    }
                    var piece = pieces[i];
                    var pw = kit.Measure(g, piece, font).Width;
                    if (draw)
                    {
                        var px0 = x + cx + lead;
                        var top = y + (lines - 1) * lineH;
                        var ascent = font.Size * font.FontFamily.GetCellAscent(font.Style) / font.FontFamily.GetEmHeight(font.Style);
                        var ty = top + baseAscent - ascent;
                        if (run.Style.HasFlag(RunStyle.Code))
                        {
                            using var bg = Gfx.RoundedRect(new RectangleF(px0 - 2, top + 1, pw + 4, lineH - 2), 3);
                            using var bgBrush = new SolidBrush(Gfx.Alpha(kit.Theme.Ink, 0.07 * color.A / 255));
                            g.FillPath(bgBrush, bg);
                        }
                        kit.Text(g, piece, font, color, px0, ty);
                    }
                    cx += lead + pw;
                    lead = 0;
                }
                pendingSpace = false;
            }
        }
        return lines * lineH;
    }

    // ------------------------------------------------------------ hit testing

    /// <summary>What is under <paramref name="p"/>: topmost first. Cards take their whole rect; shapes only their
    /// outline band, label, badge or close button, so the inside of a box stays click-through.</summary>
    public static DrawHit? HitTest(PointD p, IReadOnlyList<DrawItem> items, IReadOnlyList<DrawHit> solids, string? hover, double time)
    {
        if (hover is not null && items.FirstOrDefault(i => i.Key == hover) is { IsCard: false } h)
        {
            var close = DrawGeometry.CloseRect(h.Spec.Shape, h.Place, h.Scale).Inflate(3 * h.Scale, 3 * h.Scale);
            if (close.Contains(p))
            {
                return new DrawHit(h.Key, DrawHitKind.Close, close);
            }
        }
        for (var i = items.Count - 1; i >= 0; i--)
        {
            var it = items[i];
            if (it.Opacity(time) <= 0.3)
            {
                continue;
            }
            for (var j = solids.Count - 1; j >= 0; j--)
            {
                if (solids[j].Key == it.Key && solids[j].Kind != DrawHitKind.Close && solids[j].Rect.Contains(p))
                {
                    return solids[j];
                }
            }
            if (!it.IsCard && it.Style == InkStyle.Normal && DrawGeometry.Outline(it.Spec, it.Place, it.Scale) is { } outline)
            {
                var band = Math.Max(6 * it.Scale, LineWidth(it) / 2 + 4 * it.Scale);
                if (DrawGeometry.DistanceTo(outline.Points, p) <= band)
                {
                    return new DrawHit(it.Key, DrawHitKind.Shape, it.Place.Rect);
                }
            }
        }
        return null;
    }
}
