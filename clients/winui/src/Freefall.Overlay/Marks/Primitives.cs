namespace Freefall.Overlay.Marks;

/// <summary>A point in global physical pixels (Y down; secondary monitors may be negative).</summary>
internal readonly record struct PointD(double X, double Y)
{
    public static PointD operator +(PointD a, PointD b) => new(a.X + b.X, a.Y + b.Y);

    public static PointD operator -(PointD a, PointD b) => new(a.X - b.X, a.Y - b.Y);

    public PointD Offset(double dx, double dy) => new(X + dx, Y + dy);

    public double DistanceTo(PointD o) => Math.Sqrt((o.X - X) * (o.X - X) + (o.Y - Y) * (o.Y - Y));
}

internal readonly record struct SizeD(double Width, double Height);

/// <summary>A rectangle in global physical pixels.</summary>
internal readonly record struct RectD(double X, double Y, double W, double H)
{
    public double Left => X;

    public double Top => Y;

    public double Right => X + W;

    public double Bottom => Y + H;

    public double MidX => X + W / 2;

    public double MidY => Y + H / 2;

    public PointD Center => new(MidX, MidY);

    public PointD TopLeft => new(X, Y);

    public SizeD Size => new(W, H);

    public static RectD At(PointD p, SizeD s) => new(p.X, p.Y, s.Width, s.Height);

    public static RectD FromEdges(double left, double top, double right, double bottom) => new(left, top, right - left, bottom - top);

    /// <summary>Grow by <paramref name="dx"/>, <paramref name="dy"/> on every side (negative shrinks).</summary>
    public RectD Inflate(double dx, double dy) => new(X - dx, Y - dy, W + 2 * dx, H + 2 * dy);

    public RectD Offset(double dx, double dy) => new(X + dx, Y + dy, W, H);

    /// <summary>Half open, like CGRect: the right and bottom edges are outside.</summary>
    public bool Contains(PointD p) => p.X >= X && p.X < Right && p.Y >= Y && p.Y < Bottom;

    /// <summary>Touching edges count, and a zero-size rect inside another intersects it.</summary>
    public bool Intersects(RectD o) => X <= o.Right && o.X <= Right && Y <= o.Bottom && o.Y <= Bottom;

    public RectD Union(RectD o) =>
        FromEdges(Math.Min(X, o.X), Math.Min(Y, o.Y), Math.Max(Right, o.Right), Math.Max(Bottom, o.Bottom));

    /// <summary>The overlap, or null when the rects do not overlap.</summary>
    public RectD? Intersection(RectD o)
    {
        var l = Math.Max(X, o.X);
        var t = Math.Max(Y, o.Y);
        var r = Math.Min(Right, o.Right);
        var b = Math.Min(Bottom, o.Bottom);
        return r > l && b > t ? FromEdges(l, t, r, b) : null;
    }

    public static RectD Bounding(IReadOnlyList<PointD> pts)
    {
        if (pts.Count == 0)
        {
            return default;
        }
        double minX = pts[0].X, minY = pts[0].Y, maxX = minX, maxY = minY;
        foreach (var p in pts)
        {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }
        return FromEdges(minX, minY, maxX, maxY);
    }
}

/// <summary>One monitor: its bounds and work area in physical pixels, and its DPI scale (DPI / 96).</summary>
internal readonly record struct DisplayInfo(nint Handle, RectD Bounds, RectD WorkArea, double Scale)
{
    /// <summary>The display holding <paramref name="p"/>, else the nearest one.</summary>
    public static DisplayInfo For(PointD p, IReadOnlyList<DisplayInfo> displays)
    {
        if (displays.Count == 0)
        {
            return new DisplayInfo(0, new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 1);
        }
        foreach (var d in displays)
        {
            if (d.Bounds.Contains(p))
            {
                return d;
            }
        }
        return displays.MinBy(d => Distance(p, d.Bounds));
    }

    static double Distance(PointD p, RectD r)
    {
        var dx = Math.Max(Math.Max(r.Left - p.X, 0), p.X - r.Right);
        var dy = Math.Max(Math.Max(r.Top - p.Y, 0), p.Y - r.Bottom);
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
