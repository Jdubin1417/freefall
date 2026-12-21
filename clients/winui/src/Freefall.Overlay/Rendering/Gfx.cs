using System.Drawing;
using System.Drawing.Drawing2D;
using Freefall.Overlay.Marks;

namespace Freefall.Overlay.Rendering;

/// <summary>GDI+ helpers shared by the companion and drawing renderers.</summary>
internal static class Gfx
{
    /// <summary>The quality settings every overlay bitmap is drawn with (the windows and the smoke test).</summary>
    public static void Prepare(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        // Gamma-corrected compositing (HighQuality) is many times slower and looks no better here.
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.InterpolationMode = InterpolationMode.Bilinear;
        // Grayscale antialiasing without hinting: ClearType needs an opaque background, and
        // grid fitting spreads small text apart.
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
    }

    public static Color Alpha(Color c, double a) => Color.FromArgb((int)Math.Clamp(Math.Round(c.A * a), 0, 255), c.R, c.G, c.B);

    public static PointF F(PointD p) => new((float)p.X, (float)p.Y);

    public static RectangleF F(RectD r) => new((float)r.X, (float)r.Y, (float)r.W, (float)r.H);

    public static RectD D(RectangleF r) => new(r.X, r.Y, r.Width, r.Height);

    /// <summary>Relative luminance 0...1 (for white or dark text on a colour).</summary>
    public static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255;

    public static Pen RoundPen(Color c, float width) => new(c, width)
    {
        StartCap = LineCap.Round,
        EndCap = LineCap.Round,
        LineJoin = LineJoin.Round,
    };

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(2 * radius, Math.Min(r.Width, r.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static GraphicsPath Capsule(RectangleF r) => RoundedRect(r, r.Height / 2);

    /// <summary>A soft shadow under a rounded rect (GDI+ has no blur: one path-gradient fill that fades
    /// from the shape's core to <paramref name="blur"/> beyond its edge).</summary>
    public static void Shadow(Graphics g, RectangleF rect, float radius, float blur, float dy, Color color)
    {
        if (color.A == 0 || rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }
        blur = Math.Max(blur, 1);
        var outer = RectangleF.Inflate(rect, blur, blur);
        outer.Offset(0, dy * 0.7f);
        using var path = RoundedRect(outer, radius + blur);
        using var brush = new PathGradientBrush(path)
        {
            CenterPoint = new PointF(outer.X + outer.Width / 2, outer.Y + outer.Height / 2),
            CenterColor = color,
            SurroundColors = [Color.FromArgb(0, color)],
            FocusScales = new PointF(Math.Max(0, (outer.Width - 3 * blur) / outer.Width), Math.Max(0, (outer.Height - 3 * blur) / outer.Height)),
        };
        g.FillPath(brush, path);
    }

    /// <summary>Quadratic Bezier as GDI+'s cubic.</summary>
    public static void AddQuad(GraphicsPath path, PointF p0, PointF c, PointF p2) =>
        path.AddBezier(p0,
            new PointF(p0.X + 2f / 3 * (c.X - p0.X), p0.Y + 2f / 3 * (c.Y - p0.Y)),
            new PointF(p2.X + 2f / 3 * (c.X - p2.X), p2.Y + 2f / 3 * (c.Y - p2.Y)),
            p2);

    public static PointF[] Points(IReadOnlyList<PointD> pts, double dx = 0, double dy = 0)
    {
        var a = new PointF[pts.Count];
        for (var i = 0; i < a.Length; i++)
        {
            a[i] = new PointF((float)(pts[i].X + dx), (float)(pts[i].Y + dy));
        }
        return a;
    }

    /// <summary>A small "x" (close) in <paramref name="r"/>.</summary>
    public static void Cross(Graphics g, RectangleF r, Color color, float width)
    {
        using var pen = RoundPen(color, width);
        g.DrawLine(pen, r.Left, r.Top, r.Right, r.Bottom);
        g.DrawLine(pen, r.Right, r.Top, r.Left, r.Bottom);
    }
}
