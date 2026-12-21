using Freefall.Core.Protocol;

namespace Freefall.Overlay.Marks;

/// <summary>Where a drawing lands, in global physical pixels.</summary>
internal sealed record DrawPlacement
{
    public DrawPlacement(RectD rect, IReadOnlyList<PointD>? points = null, PointD? anchor = null)
    {
        Rect = rect;
        Points = points ?? [];
        Anchor = anchor ?? new PointD(rect.MidX, rect.Bottom);
    }

    /// <summary>Bounds of the shape (a box, the circle's square, the path's bounds).</summary>
    public RectD Rect { get; init; }

    /// <summary>Line and arrow ends, stroke and ink points (absolute).</summary>
    public IReadOnlyList<PointD> Points { get; init; }

    /// <summary>Where text, badges and cards attach.</summary>
    public PointD Anchor { get; init; }

    public DrawPlacement Offset(double dx, double dy) =>
        new(Rect.Offset(dx, dy), [.. Points.Select(p => p.Offset(dx, dy))], Anchor.Offset(dx, dy));
}

/// <summary>
/// Pure geometry for drawings (a port of the Mac app's <c>DrawGeometry</c>). Global coordinates are
/// physical pixels; every length the Mac app gives in points is multiplied by <c>scale</c> (the
/// monitor's DPI / 96).
/// </summary>
internal static class DrawGeometry
{
    /// <summary>An element's frame-pixel rectangle on screen.</summary>
    public static RectD ElementRect(MarkElement e, FrameMapping m) =>
        new(m.X + e.X * m.ScaleX, m.Y + e.Y * m.ScaleY, e.W * m.ScaleX, e.H * m.ScaleY);

    /// <summary>Where <paramref name="spec"/> lands. <paramref name="element"/>: the element's rect for <c>#N</c> lines;
    /// <paramref name="bounds"/>: the display it is on. Null when it cannot be placed (no mapping, or a free answer).</summary>
    public static DrawPlacement? Place(DrawSpec spec, FrameMapping? mapping, RectD? element = null, RectD? bounds = null, double scale = 1)
    {
        if (element is { } el)
        {
            return PlaceOnElement(spec, el, bounds, scale);
        }
        var n = spec.Nums;
        if (spec.Shape == DrawShape.Answer && n.Count == 0)
        {
            return null;
        }
        if (mapping is not { IsValid: true } m)
        {
            return null;
        }
        PointD G(int x, int y)
        {
            var (gx, gy) = m.ToGlobal(x, y);
            return new PointD(gx, gy);
        }
        switch (spec.Shape)
        {
            case DrawShape.Box or DrawShape.Highlight or DrawShape.Ellipse or DrawShape.Erase:
                {
                    if (n.Count != 4)
                    {
                        return null;
                    }
                    // ToGlobal maps a pixel to its centre; the box starts at its corner.
                    var a = G(n[0], n[1]);
                    return new DrawPlacement(new RectD(a.X - m.ScaleX / 2, a.Y - m.ScaleY / 2, n[2] * m.ScaleX, n[3] * m.ScaleY));
                }
            case DrawShape.Circle:
                {
                    if (n.Count != 3)
                    {
                        return null;
                    }
                    var c = G(n[0], n[1]);
                    var r = n[2] * m.ScaleX;
                    return new DrawPlacement(new RectD(c.X - r, c.Y - r, 2 * r, 2 * r));
                }
            case DrawShape.Line or DrawShape.Arrow:
                {
                    if (n.Count != 4)
                    {
                        return null;
                    }
                    var a = G(n[0], n[1]);
                    var b = G(n[2], n[3]);
                    return new DrawPlacement(RectD.Bounding([a, b]), [a, b], a);
                }
            case DrawShape.Stroke:
                {
                    var pts = new List<PointD>();
                    for (var j = 0; j + 1 < n.Count; j += 2)
                    {
                        pts.Add(G(n[j], n[j + 1]));
                    }
                    return pts.Count == 0 ? null : new DrawPlacement(RectD.Bounding(pts), pts);
                }
            case DrawShape.Pen or DrawShape.Marker:
                {
                    if (n.Count < 4)
                    {
                        return null;
                    }
                    long x = n[0], y = n[1];
                    var pts = new List<PointD> { G(n[0], n[1]) };
                    for (var j = 2; j + 1 < n.Count; j += 2)
                    {
                        x += n[j];
                        y += n[j + 1];
                        var (gx, gy) = m.ToGlobal(x, y);
                        pts.Add(new PointD(gx, gy));
                    }
                    return new DrawPlacement(RectD.Bounding(pts), pts);
                }
            default:
                {
                    if (n.Count != 2)
                    {
                        return null;
                    }
                    var p = G(n[0], n[1]);
                    var half = 13 * scale;
                    return new DrawPlacement(new RectD(p.X - half, p.Y - half, 2 * half, 2 * half), null, p);
                }
        }
    }

    static DrawPlacement? PlaceOnElement(DrawSpec spec, RectD el, RectD? bounds, double scale)
    {
        var c = el.Center;
        switch (spec.Shape)
        {
            case DrawShape.Box or DrawShape.Highlight:
                return new DrawPlacement(el.Inflate(4 * scale, 4 * scale));
            case DrawShape.Ellipse:
                return new DrawPlacement(el.Inflate(10 * scale, 8 * scale));
            case DrawShape.Circle:
                {
                    var r = Math.Sqrt(el.W * el.W + el.H * el.H) / 2 + 4 * scale;
                    return new DrawPlacement(new RectD(c.X - r, c.Y - r, 2 * r, 2 * r));
                }
            case DrawShape.Arrow:
                {
                    var (a, b) = ArrowToElement(el, bounds, scale);
                    return new DrawPlacement(RectD.Bounding([a, b]), [a, b], a);
                }
            case DrawShape.Step:
                {
                    // Pinned to the element's left edge, like a margin number.
                    var p = new PointD(el.Left - 4 * scale, el.MidY);
                    var half = 13 * scale;
                    return new DrawPlacement(new RectD(p.X - half, p.Y - half, 2 * half, 2 * half), null, p);
                }
            case DrawShape.Label:
                return new DrawPlacement(el, null, new PointD(el.MidX, el.Bottom + 6 * scale));
            case DrawShape.Card or DrawShape.Answer:
                return new DrawPlacement(el, null, new PointD(el.Right + 12 * scale, el.Top));
            default:
                return null;
        }
    }

    /// <summary>An arrow that comes in from outside the element (up-left first, then the other
    /// corners) and stops just short of its edge.</summary>
    public static (PointD Start, PointD End) ArrowToElement(RectD el, RectD? bounds, double scale = 1)
    {
        var reach = 90 * scale;
        var c = el.Center;
        (double Dx, double Dy)[] dirs = [(-1, -1), (1, -1), (-1, 1), (1, 1)];
        var start = new PointD(el.Left - reach, el.Top - reach * 0.6);
        foreach (var (dx, dy) in dirs)
        {
            var s = new PointD((dx < 0 ? el.Left : el.Right) + dx * reach, (dy < 0 ? el.Top : el.Bottom) + dy * reach * 0.6);
            if (bounds is not { } b || b.Inflate(-12 * scale, -12 * scale).Contains(s))
            {
                start = s;
                break;
            }
        }
        var end = EdgePoint(el.Inflate(6 * scale, 6 * scale), start, c);
        return (start, end);
    }

    /// <summary>Where the segment from <paramref name="p"/> to the centre <paramref name="c"/> enters <paramref name="r"/>.</summary>
    public static PointD EdgePoint(RectD r, PointD p, PointD c)
    {
        var dx = p.X - c.X;
        var dy = p.Y - c.Y;
        if (dx == 0 && dy == 0)
        {
            return c;
        }
        var tx = dx == 0 ? double.PositiveInfinity : r.W / 2 / Math.Abs(dx);
        var ty = dy == 0 ? double.PositiveInfinity : r.H / 2 / Math.Abs(dy);
        var t = Math.Min(Math.Min(tx, ty), 1);
        return new PointD(c.X + dx * t, c.Y + dy * t);
    }

    /// <summary>Control point of a curved arrow (quadratic), bending up the screen like the
    /// companion's flight; null when straight.</summary>
    public static PointD? ArrowControl(PointD a, PointD b, bool straight, double scale = 1)
    {
        if (straight)
        {
            return null;
        }
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var d = Math.Sqrt(dx * dx + dy * dy);
        if (d <= 1)
        {
            return null;
        }
        var nx = -dy / d;
        var ny = dx / d;
        if (ny > 0 || (ny == 0 && nx > 0))
        {
            nx = -nx;
            ny = -ny;
        }
        var bend = Math.Min(d * 0.2, 80 * scale);
        return new PointD((a.X + b.X) / 2 + nx * bend, (a.Y + b.Y) / 2 + ny * bend);
    }

    /// <summary>Direction (radians) the arrow head points: along the curve at its end.</summary>
    public static double HeadAngle(PointD a, PointD b, PointD? control)
    {
        var from = control ?? a;
        return Math.Atan2(b.Y - from.Y, b.X - from.X);
    }

    /// <summary>The two back corners of an arrow head at <paramref name="tip"/>.</summary>
    public static (PointD Left, PointD Right) HeadCorners(PointD tip, double angle, double size)
    {
        const double spread = Math.PI / 7;
        return (new PointD(tip.X - Math.Cos(angle - spread) * size, tip.Y - Math.Sin(angle - spread) * size),
                new PointD(tip.X - Math.Cos(angle + spread) * size, tip.Y - Math.Sin(angle + spread) * size));
    }

    /// <summary>Points on the quadratic Bezier a-c-b.</summary>
    public static PointD Quad(PointD a, PointD c, PointD b, double t)
    {
        var u = 1 - t;
        return new PointD(u * u * a.X + 2 * u * t * c.X + t * t * b.X, u * u * a.Y + 2 * u * t * c.Y + t * t * b.Y);
    }

    /// <summary>Points on the cubic Bezier p0-c1-c2-p3.</summary>
    public static PointD Cubic(PointD p0, PointD c1, PointD c2, PointD p3, double t)
    {
        var u = 1 - t;
        var a = u * u * u;
        var b = 3 * u * u * t;
        var c = 3 * u * t * t;
        var d = t * t * t;
        return new PointD(a * p0.X + b * c1.X + c * c2.X + d * p3.X, a * p0.Y + b * c1.Y + c * c2.Y + d * p3.Y);
    }

    /// <summary>What the secure-field check tests: the ink's rect, or the badge/text/card anchor and its shape.</summary>
    public static RectD CoverRect(DrawPlacement place, DrawShape shape, double scale)
    {
        if (shape is DrawShape.Step or DrawShape.Label or DrawShape.Text or DrawShape.Card or DrawShape.Answer)
        {
            var h = 14 * scale;
            return new RectD(place.Anchor.X - h, place.Anchor.Y - h, 2 * h, 2 * h).Union(place.Rect);
        }
        return place.Rect.Inflate(4 * scale, 4 * scale);
    }

    /// <summary>Keep a <paramref name="size"/> box near <paramref name="anchor"/> inside <paramref name="bounds"/>
    /// (a margin all round, a larger top inset): right of the anchor, else left, else below; then clamped.
    /// Without an anchor: the top-right corner.</summary>
    public static RectD PlaceCard(SizeD size, RectD? anchor, RectD bounds, double scale = 1, double margin = 16, double topInset = 40)
    {
        var m = margin * scale;
        var top = topInset * scale;
        var gap = 14 * scale;
        var area = new RectD(bounds.X + m, bounds.Y + top, bounds.W - 2 * m, bounds.H - top - m);
        RectD r;
        if (anchor is { } a)
        {
            RectD[] options =
            [
                new(a.Right + gap, a.Top, size.Width, size.Height),
                new(a.Left - gap - size.Width, a.Top, size.Width, size.Height),
                new(a.Left, a.Bottom + gap, size.Width, size.Height),
            ];
            r = options.FirstOrDefault(o => area.Contains(o.TopLeft) && area.Contains(new PointD(o.Right, o.Top)), options[0]);
        }
        else
        {
            r = new RectD(area.Right - size.Width, area.Top, size.Width, size.Height);
        }
        var x = Math.Min(Math.Max(r.X, area.X), area.Right - size.Width);
        var y = Math.Min(Math.Max(r.Y, area.Y), Math.Max(area.Y, area.Bottom - size.Height));
        return new RectD(x, y, size.Width, size.Height);
    }

    /// <summary>A shape's label pill, its top centred under <paramref name="anchor"/>.</summary>
    public static RectD LabelRect(PointD anchor, SizeD size) => new(anchor.X - size.Width / 2, anchor.Y, size.Width, size.Height);

    /// <summary>Where a shape's label goes (the pill's top centre): beside the shape when the display has
    /// room, else under it, else over it. Arrows label their tail; badges their left (else right).</summary>
    public static PointD LabelAnchor(DrawShape shape, DrawPlacement p, SizeD size, RectD? bounds, double scale)
    {
        switch (shape)
        {
            case DrawShape.Arrow or DrawShape.Line:
                {
                    var a = p.Points.Count > 0 ? p.Points[0] : p.Anchor;
                    var b = p.Points.Count > 0 ? p.Points[^1] : p.Anchor;
                    return new PointD(a.X, a.Y <= b.Y ? a.Y - size.Height - 8 * scale : a.Y + 8 * scale);
                }
            case DrawShape.Step:
                {
                    var off = 13 * scale + 6 * scale + size.Width / 2;
                    var left = new PointD(p.Anchor.X - off, p.Anchor.Y - size.Height / 2);
                    if (bounds is not { } b || left.X - size.Width / 2 >= b.Left + 8 * scale)
                    {
                        return left;
                    }
                    return new PointD(p.Anchor.X + off, p.Anchor.Y - size.Height / 2);
                }
            default:
                {
                    var side = new PointD(p.Rect.Right + 10 * scale + size.Width / 2, p.Rect.MidY - size.Height / 2);
                    if (bounds is not { } b || side.X + size.Width / 2 <= b.Right - 8 * scale)
                    {
                        return side;
                    }
                    var below = new PointD(p.Rect.MidX, p.Rect.Bottom + 8 * scale);
                    return below.Y + size.Height + 8 * scale > b.Bottom
                        ? new PointD(p.Rect.MidX, p.Rect.Top - size.Height - 8 * scale)
                        : below;
                }
        }
    }

    /// <summary>The close button of a drawing: its top-right corner (an arrow's tail, a badge's corner).</summary>
    public static RectD CloseRect(DrawShape shape, DrawPlacement p, double scale)
    {
        var corner = shape switch
        {
            DrawShape.Arrow or DrawShape.Line => p.Points.Count > 0 ? p.Points[0] : p.Anchor,
            DrawShape.Step or DrawShape.Label or DrawShape.Text => new PointD(p.Anchor.X + 14 * scale, p.Anchor.Y - 14 * scale),
            _ => new PointD(p.Rect.Right, p.Rect.Top),
        };
        var d = 18 * scale;
        return new RectD(corner.X - d / 2, corner.Y - d / 2, d, d);
    }

    /// <summary>The outline a shape strokes, as a polyline in global pixels (null for badges, text and cards).
    /// Circles start at the top so they draw the way a hand would.</summary>
    public static ShapeOutline? Outline(DrawSpec spec, DrawPlacement p, double scale)
    {
        switch (spec.Shape)
        {
            case DrawShape.Box or DrawShape.Highlight:
                return new ShapeOutline(RoundedRect(p.Rect, Math.Min(8 * scale, Math.Min(p.Rect.W, p.Rect.H) / 3)), true);
            case DrawShape.Circle or DrawShape.Ellipse:
                {
                    var pts = new List<PointD>(73);
                    var c = p.Rect.Center;
                    for (var i = 0; i <= 72; i++)
                    {
                        var a = -Math.PI / 2 + 2 * Math.PI * i / 72;
                        pts.Add(new PointD(c.X + p.Rect.W / 2 * Math.Cos(a), c.Y + p.Rect.H / 2 * Math.Sin(a)));
                    }
                    return new ShapeOutline(pts, true);
                }
            case DrawShape.Line:
                return p.Points.Count < 2 ? null : new ShapeOutline([p.Points[0], p.Points[^1]], false);
            case DrawShape.Arrow:
                {
                    if (p.Points.Count < 2)
                    {
                        return null;
                    }
                    var a = p.Points[0];
                    var b = p.Points[^1];
                    if (ArrowControl(a, b, spec.Straight, scale) is not { } ctl)
                    {
                        return new ShapeOutline([a, b], false);
                    }
                    var pts = new List<PointD>(41);
                    for (var i = 0; i <= 40; i++)
                    {
                        pts.Add(Quad(a, ctl, b, i / 40.0));
                    }
                    return new ShapeOutline(pts, false);
                }
            case DrawShape.Stroke or DrawShape.Pen or DrawShape.Marker:
                return p.Points.Count == 0 ? null : new ShapeOutline(Smooth.Sample(p.Points), false);
            default:
                return null;
        }
    }

    static List<PointD> RoundedRect(RectD r, double radius)
    {
        var pts = new List<PointD>();
        const int steps = 6;
        void Corner(double cx, double cy, double from)
        {
            for (var i = 0; i <= steps; i++)
            {
                var a = from + Math.PI / 2 * i / steps;
                pts.Add(new PointD(cx + radius * Math.Cos(a), cy + radius * Math.Sin(a)));
            }
        }
        // From the top-left, round clockwise, ending where it began.
        Corner(r.Right - radius, r.Top + radius, -Math.PI / 2);
        Corner(r.Right - radius, r.Bottom - radius, 0);
        Corner(r.Left + radius, r.Bottom - radius, Math.PI / 2);
        Corner(r.Left + radius, r.Top + radius, Math.PI);
        pts.Insert(0, new PointD(r.Left + radius, r.Top));
        pts[^1] = pts[0];
        return pts;
    }

    /// <summary>Distance from <paramref name="p"/> to the polyline.</summary>
    public static double DistanceTo(IReadOnlyList<PointD> pts, PointD p)
    {
        if (pts.Count == 0)
        {
            return double.PositiveInfinity;
        }
        if (pts.Count == 1)
        {
            return pts[0].DistanceTo(p);
        }
        var best = double.PositiveInfinity;
        for (var i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var len2 = dx * dx + dy * dy;
            var t = len2 == 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0, 1);
            best = Math.Min(best, p.DistanceTo(new PointD(a.X + t * dx, a.Y + t * dy)));
        }
        return best;
    }
}

/// <summary>A stroked outline: its points, and whether it closes on itself once drawn in full.</summary>
internal sealed record ShapeOutline(IReadOnlyList<PointD> Points, bool Closed);

/// <summary>Catmull-Rom smoothing: a cubic Bezier per segment through every point.</summary>
internal static class Smooth
{
    public readonly record struct Segment(PointD C1, PointD C2, PointD End);

    public static IReadOnlyList<Segment> Segments(IReadOnlyList<PointD> pts)
    {
        var list = new List<Segment>();
        for (var i = 0; i + 1 < pts.Count; i++)
        {
            var p0 = pts[Math.Max(0, i - 1)];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = pts[Math.Min(pts.Count - 1, i + 2)];
            var c1 = new PointD(p1.X + (p2.X - p0.X) / 6, p1.Y + (p2.Y - p0.Y) / 6);
            var c2 = new PointD(p2.X - (p3.X - p1.X) / 6, p2.Y - (p3.Y - p1.Y) / 6);
            list.Add(new Segment(c1, c2, p2));
        }
        return list;
    }

    /// <summary>The smoothed curve as a dense polyline through every point.</summary>
    public static List<PointD> Sample(IReadOnlyList<PointD> pts, int perSegment = 12)
    {
        var list = new List<PointD>();
        if (pts.Count == 0)
        {
            return list;
        }
        list.Add(pts[0]);
        var start = pts[0];
        foreach (var s in Segments(pts))
        {
            for (var i = 1; i <= perSegment; i++)
            {
                list.Add(DrawGeometry.Cubic(start, s.C1, s.C2, s.End, (double)i / perSegment));
            }
            start = s.End;
        }
        return list;
    }
}

/// <summary>A polyline walked by length: ink pacing, draw-in and the companion following the pen.</summary>
internal static class Polyline
{
    public static double Length(IReadOnlyList<PointD> pts)
    {
        var total = 0.0;
        for (var i = 0; i + 1 < pts.Count; i++)
        {
            total += pts[i].DistanceTo(pts[i + 1]);
        }
        return total;
    }

    /// <summary>The point <paramref name="fraction"/> (0...1) of the way along.</summary>
    public static PointD? PointAt(IReadOnlyList<PointD> pts, double fraction)
    {
        if (pts.Count == 0)
        {
            return null;
        }
        var total = Length(pts);
        if (total <= 0)
        {
            return pts[0];
        }
        var left = Math.Clamp(fraction, 0, 1) * total;
        for (var i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            var d = a.DistanceTo(b);
            if (left <= d)
            {
                var k = d == 0 ? 0 : left / d;
                return new PointD(a.X + (b.X - a.X) * k, a.Y + (b.Y - a.Y) * k);
            }
            left -= d;
        }
        return pts[^1];
    }

    /// <summary>The first <paramref name="fraction"/> of the polyline (the part drawn so far).</summary>
    public static IReadOnlyList<PointD> Trim(IReadOnlyList<PointD> pts, double fraction)
    {
        if (fraction >= 1 || pts.Count < 2)
        {
            return pts;
        }
        var list = new List<PointD> { pts[0] };
        if (fraction <= 0)
        {
            return list;
        }
        var left = fraction * Length(pts);
        for (var i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            var d = a.DistanceTo(b);
            if (left <= d)
            {
                var k = d == 0 ? 0 : left / d;
                list.Add(new PointD(a.X + (b.X - a.X) * k, a.Y + (b.Y - a.Y) * k));
                return list;
            }
            list.Add(b);
            left -= d;
        }
        return list;
    }

    /// <summary>How long ink takes to draw at <paramref name="pixelsPerSecond"/> (0.2-6 s).</summary>
    public static double Duration(IReadOnlyList<PointD> pts, double pixelsPerSecond) =>
        Math.Clamp(Length(pts) / Math.Max(pixelsPerSecond, 1), 0.2, 6);
}
