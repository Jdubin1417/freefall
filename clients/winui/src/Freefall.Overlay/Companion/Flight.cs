using Freefall.Overlay.Marks;

namespace Freefall.Overlay.Companion;

/// <summary>
/// The Drop's flight from S to T (a port of the Mac app's <c>Flight</c>): a quadratic Bezier that
/// always arcs over (up the screen), eased in and out. Global physical pixels; distances the Mac
/// app gives in points are multiplied by the display scale.
/// </summary>
internal sealed record Flight(PointD Start, PointD Control, PointD End, double Duration, double StartTime, double Scale)
{
    public const double MaxTilt = 40;
    public const int TrailSamples = 12;
    public const double TrailStep = 0.022;

    /// <summary>How fast the companion glides (Settings: slow, normal, fast).</summary>
    public static double SpeedFactor(string? speed) => speed switch
    {
        "slow" => 0.65,
        "fast" => 1.6,
        _ => 1,
    };

    /// <summary>clamp(d / 900, 0.55, 1.2) / speed, with d in points.</summary>
    public static double FlightDuration(double distancePt, double speedFactor) =>
        Math.Clamp(distancePt / 900, 0.55, 1.2) / (speedFactor > 0 ? speedFactor : 1);

    /// <summary>How high the arc lifts: min(d * 0.22, 110 pt).</summary>
    public static double ArcLift(double distancePx, double scale) => Math.Min(distancePx * 0.22, 110 * scale);

    public static Flight Plan(PointD s, PointD t, double time, double speedFactor = 1, double scale = 1)
    {
        var dx = t.X - s.X;
        var dy = t.Y - s.Y;
        var d = Math.Max(0.001, Math.Sqrt(dx * dx + dy * dy));
        var mid = new PointD((s.X + t.X) / 2, (s.Y + t.Y) / 2);
        // The two unit normals of S->T; pick the one pointing up the screen (negative Y).
        var nx = -dy / d;
        var ny = dx / d;
        if (ny > 0 || (ny == 0 && nx > 0))
        {
            nx = -nx;
            ny = -ny;
        }
        var lift = ArcLift(d, scale);
        var c = new PointD(mid.X + nx * lift, mid.Y + ny * lift);
        return new Flight(s, c, t, FlightDuration(d / Math.Max(scale, 0.1), speedFactor), time, scale);
    }

    public static double EaseInOutCubic(double u) => u < 0.5 ? 4 * u * u * u : 1 - Math.Pow(-2 * u + 2, 3) / 2;

    /// <summary>Linear progress 0...1 at <paramref name="time"/>.</summary>
    public double Progress(double time) => Math.Clamp((time - StartTime) / Duration, 0, 1);

    public bool Finished(double time) => time >= StartTime + Duration;

    public double EndTime => StartTime + Duration;

    public PointD Point(double e) => DrawGeometry.Quad(Start, Control, End, e);

    public PointD Tangent(double e) =>
        new(2 * (1 - e) * (Control.X - Start.X) + 2 * e * (End.X - Control.X),
            2 * (1 - e) * (Control.Y - Start.Y) + 2 * e * (End.Y - Control.Y));

    /// <summary>Position, tilt (degrees) and scale of the Drop at <paramref name="time"/>.</summary>
    public (PointD Point, double Tilt, double Scale) Pose(double time)
    {
        var u = Progress(time);
        var e = EaseInOutCubic(u);
        var tan = Tangent(e);
        // Rotate toward travel; the Drop's tip points up-left (-135 degrees) at rest.
        var angle = Math.Atan2(tan.Y, tan.X) * 180 / Math.PI + 135;
        while (angle > 180)
        {
            angle -= 360;
        }
        while (angle < -180)
        {
            angle += 360;
        }
        var w = Math.Sin(Math.PI * u);
        return (Point(e), Math.Clamp(angle * w, -MaxTilt, MaxTilt), 1 + 0.12 * w);
    }

    /// <summary>Trail samples behind the Drop, newest first: point, diameter (pixels), opacity.</summary>
    public IReadOnlyList<(PointD Point, double Size, double Alpha)> Trail(double time)
    {
        var list = new List<(PointD, double, double)>();
        if (Finished(time))
        {
            return list;
        }
        for (var i = 1; i <= TrailSamples; i++)
        {
            var t = time - i * TrailStep;
            if (t <= StartTime)
            {
                break;
            }
            var k = (double)(i - 1) / (TrailSamples - 1);
            list.Add((Point(EaseInOutCubic(Progress(t))), (7 - 6 * k) * Scale, 0.45 * (1 - k)));
        }
        return list;
    }
}
