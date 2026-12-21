using System.Drawing;
using System.Drawing.Drawing2D;
using Freefall.Overlay.Companion;
using Freefall.Overlay.Marks;

namespace Freefall.Overlay.Rendering;

/// <summary>The companion window's layout in points: a box that moves with the Drop.</summary>
internal static class BuddyLayout
{
    public const double Width = 600;
    public const double Height = 150;

    /// <summary>The Drop's centre in the window (points); its tip is 13 pt up and left of it.</summary>
    public static readonly PointD Center = new(300, 64);

    public static PointD TipLocal(double scale) => new((Center.X - 13) * scale, (Center.Y - 13) * scale);
}

/// <summary>Everything the companion window shows this frame, in the window's pixels.</summary>
internal sealed class BuddyScene
{
    public double Scale { get; init; } = 1;

    /// <summary>The Drop's tip (its hotspot) in window pixels.</summary>
    public PointD Tip { get; init; }

    public BuddyState State { get; init; }

    public double Time { get; init; }

    public double Breath { get; init; }

    public double Tilt { get; init; }

    public double PoseScale { get; init; } = 1;

    public double Shake { get; init; }

    public double MicLevel { get; init; }

    public bool ShowDrop { get; init; } = true;

    public bool ReduceMotion { get; init; }

    public double? BurstAge { get; init; }

    public IReadOnlyList<(PointD Point, double Size, double Alpha)> Trail { get; init; } = [];

    public (PointD Point, double Age)? Ripple { get; init; }

    public string LabelText { get; init; } = "";

    public bool NoticeClickable { get; init; }

    public ConfirmView? Confirm { get; init; }

    public SpeechBubble? Bubble { get; init; }

    /// <summary>The bubble sits left of the Drop (near the display's right edge).</summary>
    public bool BubbleOnLeft { get; init; }

    /// <summary>Where pills must stay (the display, in window pixels).</summary>
    public RectD? Fit { get; init; }

    public string? Hover { get; init; }

    public string? Pressed { get; init; }
}

/// <summary>Something clickable the companion drew: pill, stop, notice, cancel or now (window pixels).</summary>
internal readonly record struct BuddyHit(string Id, RectD Rect);

/// <summary>What a companion frame looks like, quantized: equal looks draw the same pixels, so the
/// window repaints only when this changes (idle breathing steps 24 times a cycle, not 60 times a second).</summary>
internal readonly record struct BuddyLook(
    int Ox, int Oy, int TipX, int TipY, int Scale, BuddyState State, string Label, bool Notice, bool Drop,
    int Tilt, int Size, int Shake, int Breath, int Mic, int Burst, int Ripple, int Trail,
    string? Confirm, int Remaining, int Seconds, string? Bubble, int Visible, int Fade, int Caret, int Shimmer,
    string? Hover, string? Pressed, bool Left, int FitX, int FitY, bool Dark)
{
    public static BuddyLook Of(BuddyScene sc, int ox, int oy, bool dark)
    {
        static int Q(double v, double steps) => (int)Math.Round(v * steps);
        var t = sc.Time;
        var c = sc.Confirm;
        var b = sc.Bubble;
        return new BuddyLook(
            ox, oy, Q(sc.Tip.X, 8), Q(sc.Tip.Y, 8), Q(sc.Scale, 100), sc.State, sc.LabelText, sc.NoticeClickable, sc.ShowDrop,
            Q(sc.Tilt, 2), Q(sc.PoseScale, 200), Q(sc.Shake, 4), Q(sc.Breath, 24),
            sc.State == BuddyState.Listening ? Q(sc.MicLevel, 32) + 100 * Q(Math.Cos(2 * Math.PI * t / 1.2), 16) : 0,
            sc.BurstAge is double burst && burst < 0.6 ? Q(burst, 60) : -1,
            sc.Ripple is { } r && r.Age < 0.6 ? Q(r.Age, 60) : -1,
            sc.Trail.Count,
            c?.Summary, c is null ? -1 : Q(c.Remaining(t) / c.Total, 240), c?.Seconds(t) ?? -1,
            b?.Text, b?.Visible(t) ?? -1, b is null ? -1 : Q(b.Opacity(t), 32), b is { IsSay: false } && t % 1 < 0.5 ? 1 : 0,
            sc.State == BuddyState.Thinking && !sc.ReduceMotion ? Q(t, 60) : 0,
            sc.Hover, sc.Pressed, sc.BubbleOnLeft, Q(sc.Fit?.X ?? 0, 1), Q(sc.Fit?.Y ?? 0, 1), dark);
    }
}

/// <summary>Draws the Drop, its capsule, the confirmation pill and the speech bubble (the Mac app's BuddyViews).</summary>
internal static class BuddyRenderer
{
    public const string Pill = "pill";
    public const string Stop = "stop";
    public const string NoticeHit = "notice";
    public const string Cancel = "cancel";
    public const string Now = "now";

    const double LabelPx = 12.5;
    const double CalloutPx = 12;
    const double MonoPx = 11;
    const double BubblePx = 13.5;

    public static List<BuddyHit> Render(Graphics g, BuddyScene sc, RenderKit kit)
    {
        var hits = new List<BuddyHit>();
        var th = kit.Theme;
        var s = (float)sc.Scale;
        var center = new PointD(sc.Tip.X + 13 * s, sc.Tip.Y + 13 * s);
        if (sc.ShowDrop)
        {
            foreach (var (p, size, alpha) in sc.Trail)
            {
                using var b = new SolidBrush(Gfx.Alpha(th.Canopy, alpha));
                g.FillEllipse(b, (float)(p.X - size / 2), (float)(p.Y - size / 2), (float)size, (float)size);
            }
            if (sc.Ripple is { } r)
            {
                var k = Math.Clamp(r.Age / 0.6, 0, 1);
                var d = (float)(26 * s * (0.4 + 1.2 * k));
                using var pen = new Pen(Gfx.Alpha(th.Canopy, 0.7 * (1 - k)), 2 * s);
                g.DrawEllipse(pen, (float)r.Point.X - d / 2, (float)r.Point.Y - d / 2, d, d);
            }
            DrawDrop(g, sc, th);
            if (sc.Bubble is { } bubble)
            {
                DrawBubble(g, sc, kit, bubble, center);
            }
        }
        if (sc.Confirm is { } c)
        {
            ConfirmPill(g, sc, kit, c, center, hits);
        }
        else if (sc.ShowDrop && sc.State != BuddyState.Idle && sc.LabelText.Length > 0)
        {
            LabelPill(g, sc, kit, center, hits);
        }
        return hits;
    }

    /// <summary>The Drop: a circle (r 9, centre 16,16 in a 28 pt box) with a tangent point at (3, 3), the hotspot.</summary>
    public static GraphicsPath DropPath()
    {
        var path = new GraphicsPath();
        path.AddLine(3f, 3f, 18.43f, 7.34f);
        var a0 = Math.Atan2(7.34 - 16, 18.43 - 16) * 180 / Math.PI;
        var a1 = Math.Atan2(18.43 - 16, 7.34 - 16) * 180 / Math.PI;
        path.AddArc(7f, 7f, 18f, 18f, (float)a0, (float)(a1 - a0));
        path.CloseFigure();
        return path;
    }

    static void DrawDrop(Graphics g, BuddyScene sc, Theme th)
    {
        var s = (float)sc.Scale;
        var state = g.Save();
        g.TranslateTransform((float)(sc.Tip.X - 3 * s + sc.Shake), (float)(sc.Tip.Y - 3 * s - 1.5 * sc.Breath * s));
        g.ScaleTransform(s, s);
        g.TranslateTransform(16, 16);
        g.RotateTransform((float)sc.Tilt);
        var k = (float)(sc.PoseScale * (1 + 0.035 * sc.Breath));
        g.ScaleTransform(k, k);
        g.TranslateTransform(-16, -16);

        if (sc.State == BuddyState.Listening)
        {
            var lv = sc.MicLevel;
            Ring(g, sc.ReduceMotion ? 1.3 : 1 + lv * 0.9, Gfx.Alpha(th.Canopy, sc.ReduceMotion ? 0.2 + lv * 0.5 : 0.55), 1.6f);
            if (!sc.ReduceMotion)
            {
                Ring(g, 1.3 + lv * 1.3, Gfx.Alpha(th.Canopy, 0.22), 1.2f);
            }
        }
        if (sc.BurstAge is double b && b < 0.6)
        {
            Ring(g, 0.6 + 1.6 * (b / 0.6), Gfx.Alpha(th.Landed, 0.5 * (1 - b / 0.6)), 2f);
        }

        // Glow: the state colour pooled under the body.
        var (glow, radius, dy) = th.Glow(sc.State);
        using (var glowPath = new GraphicsPath())
        {
            var gr = (float)(9 + radius * 1.1);
            glowPath.AddEllipse(16 - gr, 16 + (float)dy * 0.5f - gr, 2 * gr, 2 * gr);
            using var glowBrush = new PathGradientBrush(glowPath)
            {
                CenterColor = glow,
                SurroundColors = [Color.FromArgb(0, glow)],
                FocusScales = new PointF(0.35f, 0.35f),
            };
            g.FillPath(glowBrush, glowPath);
        }

        using var drop = DropPath();
        var colors = th.Body(sc.State);
        using (var body = new LinearGradientBrush(new PointF(4, 4), new PointF(25, 25), colors[0], colors[2]))
        {
            body.InterpolationColors = new ColorBlend { Colors = colors, Positions = [0f, 0.5f, 1f] };
            g.FillPath(body, drop);
        }
        if (sc.State == BuddyState.Thinking && !sc.ReduceMotion)
        {
            Shimmer(g, drop, sc.Time, th);
        }
        // The highlight: a soft white oval on the body's upper left.
        var hs = g.Save();
        g.TranslateTransform(12.5f, 12.5f);
        g.RotateTransform(-45);
        using (var hl = new SolidBrush(Color.FromArgb(89, 255, 255, 255)))
        {
            g.FillEllipse(hl, -4.5f, -3f, 9f, 6f);
        }
        g.Restore(hs);
        using (var outline = new Pen(Color.FromArgb(242, 255, 255, 255), 1.6f) { LineJoin = LineJoin.Round })
        {
            g.DrawPath(outline, drop);
        }
        Glyph(g, sc.State);
        g.Restore(state);
    }

    static void Ring(Graphics g, double scale, Color color, float width)
    {
        var r = (float)(11 * scale);
        using var pen = new Pen(color, width);
        g.DrawEllipse(pen, 16 - r, 16 - r, 2 * r, 2 * r);
    }

    /// <summary>A light band sweeping across the body every 1.1 s.</summary>
    static void Shimmer(Graphics g, GraphicsPath drop, double time, Theme th)
    {
        var phase = time % 1.1 / 1.1;
        var x = (float)(-24 + 48 * phase);
        var clip = g.Clip;
        g.SetClip(drop, CombineMode.Intersect);
        var st = g.Save();
        g.TranslateTransform(14 + x, 14);
        g.RotateTransform(25);
        var band = new RectangleF(-7, -24, 14, 48);
        using (var brush = new LinearGradientBrush(new PointF(-7, 0), new PointF(7, 0), Color.Transparent, Color.Transparent))
        {
            brush.InterpolationColors = new ColorBlend
            {
                Colors = [Color.FromArgb(0, 255, 255, 255), Color.FromArgb(204, 255, 255, 255), Gfx.Alpha(th.Sky, 0.5), Color.FromArgb(0, th.Sky)],
                Positions = [0f, 0.4f, 0.7f, 1f],
            };
            g.FillRectangle(brush, band);
        }
        g.Restore(st);
        g.Clip = clip;
        clip.Dispose();
    }

    /// <summary>Inner glyph: pause bars, a check or "!".</summary>
    static void Glyph(Graphics g, BuddyState state)
    {
        using var white = new SolidBrush(Color.White);
        switch (state)
        {
            case BuddyState.Paused or BuddyState.Waiting:
                using (var a = Gfx.RoundedRect(new RectangleF(12.7f, 12.5f, 2.2f, 7f), 0.8f))
                using (var b = Gfx.RoundedRect(new RectangleF(17.1f, 12.5f, 2.2f, 7f), 0.8f))
                {
                    g.FillPath(white, a);
                    g.FillPath(white, b);
                }
                break;
            case BuddyState.Error:
                using (var bar = Gfx.RoundedRect(new RectangleF(14.9f, 11.0f, 2.2f, 6.2f), 1.1f))
                {
                    g.FillPath(white, bar);
                }
                g.FillEllipse(white, 14.8f, 18.4f, 2.4f, 2.4f);
                break;
            case BuddyState.Done:
                using (var pen = Gfx.RoundPen(Color.White, 1.9f))
                {
                    g.DrawLines(pen, [new PointF(12.6f, 16.2f), new PointF(15.0f, 18.6f), new PointF(19.6f, 13.6f)]);
                }
                break;
        }
    }

    static RectD KeepInside(RectD r, RectD? fit, double margin)
    {
        if (fit is not { } f)
        {
            return r;
        }
        var x = Math.Clamp(r.X, f.X + margin, Math.Max(f.X + margin, f.Right - margin - r.W));
        return r with { X = x };
    }

    /// <summary>Capsule under the Drop: state dot, words, stop button.</summary>
    static void LabelPill(Graphics g, BuddyScene sc, RenderKit kit, PointD center, List<BuddyHit> hits)
    {
        var th = kit.Theme;
        var s = (float)sc.Scale;
        var font = kit.Semibold(LabelPx * s);
        var text = kit.Ellipsize(g, sc.LabelText, font, 300 * s);
        var tw = kit.Measure(g, text, font).Width;
        var info = sc.NoticeClickable && kit.Icons(11 * s) is not null;
        float h = 26 * s;
        var w = 10 * s + 6 * s + 7 * s + tw + (info ? 5 * s + 12 * s : 0) + 7 * s + 18 * s + 4 * s;
        var rect = KeepInside(new RectD(center.X - w / 2, center.Y + 24 * s, w, h), sc.Fit, 8 * s);
        var r = Gfx.F(rect);
        using (var path = Gfx.Capsule(r))
        {
            kit.Surface(g, path, r, r.Height / 2, s);
        }
        var x = r.X + 10 * s;
        var midY = r.Y + h / 2;
        var dotAlpha = sc.State == BuddyState.Listening && !sc.ReduceMotion ? 0.55 + 0.45 * Math.Cos(2 * Math.PI * sc.Time / 1.2) : 1;
        using (var dot = new SolidBrush(Gfx.Alpha(th.Dot(sc.State), dotAlpha)))
        {
            g.FillEllipse(dot, x, midY - 3 * s, 6 * s, 6 * s);
        }
        x += 13 * s;
        var ty = RenderKit.Top(font, midY);
        kit.Text(g, text, font, th.Ink, x, ty);
        if (sc.State == BuddyState.Thinking && !sc.ReduceMotion && tw > 0)
        {
            // A sky-blue sheen sweeping along the word.
            var phase = (float)(sc.Time % 1.1 / 1.1);
            using var sheen = new LinearGradientBrush(new PointF(x - 1, 0), new PointF(x + tw + 1, 0), Color.Transparent, Color.Transparent);
            var p0 = Math.Clamp(phase - 0.25f, 0.001f, 0.997f);
            var p1 = Math.Clamp(phase, p0 + 0.001f, 0.998f);
            var p2 = Math.Clamp(phase + 0.25f, p1 + 0.001f, 0.999f);
            sheen.InterpolationColors = new ColorBlend
            {
                Colors = [Color.FromArgb(0, th.Sky), Color.FromArgb(0, th.Sky), th.Sky, Color.FromArgb(0, th.Sky), Color.FromArgb(0, th.Sky)],
                Positions = [0f, p0, p1, p2, 1f],
            };
            kit.Text(g, text, font, sheen, x, ty);
        }
        x += tw;
        if (info && kit.Icons(11 * s) is { } icons)
        {
            x += 5 * s;
            kit.Text(g, "\uE946", icons, th.Ink2, x, RenderKit.Top(icons, midY) + 1.5f * s);
            x += 12 * s;
        }
        x += 7 * s;
        var stop = new RectangleF(x, midY - 9 * s, 18 * s, 18 * s);
        var stopHover = sc.Pressed == Stop ? 0.22 : sc.Hover == Stop ? 0.16 : 0.10;
        using (var circle = new SolidBrush(Gfx.Alpha(th.Ink, stopHover)))
        {
            g.FillEllipse(circle, stop);
        }
        using (var square = Gfx.RoundedRect(new RectangleF(stop.X + 5.5f * s, stop.Y + 5.5f * s, 7 * s, 7 * s), 1.5f * s))
        using (var ink = new SolidBrush(th.Ink))
        {
            g.FillPath(ink, square);
        }
        hits.Add(new BuddyHit(Pill, rect));
        if (sc.NoticeClickable)
        {
            hits.Add(new BuddyHit(NoticeHit, new RectD(rect.X, rect.Y, stop.X - r.X - 2 * s, h)));
        }
        hits.Add(new BuddyHit(Stop, Gfx.D(stop).Inflate(3 * s, 3 * s)));
    }

    /// <summary>Countdown ring, summary, "in N s", Cancel and Now. Never approves by itself.</summary>
    static void ConfirmPill(Graphics g, BuddyScene sc, RenderKit kit, ConfirmView c, PointD center, List<BuddyHit> hits)
    {
        var th = kit.Theme;
        var s = (float)sc.Scale;
        var remaining = c.Remaining(sc.Time);
        var secs = c.Seconds(sc.Time);
        var label = kit.Semibold(LabelPx * s);
        var callout = kit.Regular(CalloutPx * s);
        var mono = kit.Mono(MonoPx * s, bold: true);
        var summary = kit.Ellipsize(g, c.Summary.Trim(), label, 260 * s);
        var inText = $"in {secs} s";
        var sw = kit.Measure(g, summary, label).Width;
        var iw = kit.Measure(g, inText, callout).Width;
        var cw = kit.Measure(g, "Cancel", label).Width + 18 * s;
        var nw = kit.Measure(g, "Now", label).Width + 18 * s;
        float h = 34 * s;
        var gap = 8 * s;
        var divider = Math.Max(1, 0.75f * s);
        var w = 6 * s + 22 * s + gap + sw + gap + iw + gap + divider + gap + cw + gap + nw + 6 * s;
        var rect = KeepInside(new RectD(center.X - w / 2, center.Y + 20 * s, w, h), sc.Fit, 8 * s);
        var r = Gfx.F(rect);
        using (var path = Gfx.Capsule(r))
        {
            kit.Surface(g, path, r, r.Height / 2, s);
        }
        var midY = r.Y + h / 2;
        var x = r.X + 6 * s;
        var ring = new RectangleF(x + 1.1f * s, midY - 9.9f * s, 19.8f * s, 19.8f * s);
        using (var track = new Pen(Gfx.Alpha(th.Ink, 0.12), 2.2f * s))
        {
            g.DrawEllipse(track, ring);
        }
        if (remaining > 0)
        {
            using var progress = Gfx.RoundPen(th.Hold, 2.2f * s);
            g.DrawArc(progress, ring, -90, (float)(360 * remaining / c.Total));
        }
        var secText = secs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var secW = kit.Measure(g, secText, mono).Width;
        kit.Text(g, secText, mono, th.Ink, x + 11 * s - secW / 2, RenderKit.Top(mono, midY));
        x += 22 * s + gap;
        kit.Text(g, summary, label, th.Ink, x, RenderKit.Top(label, midY));
        x += sw + gap;
        kit.Text(g, inText, callout, th.Ink2, x, RenderKit.Top(callout, midY));
        x += iw + gap;
        using (var line = new SolidBrush(th.HairlineStrong))
        {
            g.FillRectangle(line, x, midY - 9 * s, divider, 18 * s);
        }
        x += divider + gap;
        var cancel = new RectangleF(x, midY - 11 * s, cw, 22 * s);
        var fill = sc.Pressed == Cancel ? 0.16 : sc.Hover == Cancel ? 0.11 : 0.07;
        using (var cp = Gfx.Capsule(cancel))
        using (var cb = new SolidBrush(Gfx.Alpha(th.Ink, fill)))
        {
            g.FillPath(cb, cp);
        }
        kit.Text(g, "Cancel", label, th.Ink, cancel.X + 9 * s, RenderKit.Top(label, midY));
        x += cw + gap;
        var now = new RectangleF(x, midY - 11 * s, nw, 22 * s);
        if (sc.Hover == Now || sc.Pressed == Now)
        {
            using var np = Gfx.Capsule(now);
            using var nb = new SolidBrush(Gfx.Alpha(th.Canopy, sc.Pressed == Now ? 0.18 : 0.10));
            g.FillPath(nb, np);
        }
        kit.Text(g, "Now", label, th.Canopy, now.X + 9 * s, RenderKit.Top(label, midY));
        hits.Add(new BuddyHit(Pill, rect));
        hits.Add(new BuddyHit(Cancel, Gfx.D(cancel).Inflate(2 * s, 4 * s)));
        hits.Add(new BuddyHit(Now, Gfx.D(now).Inflate(2 * s, 4 * s)));
    }

    /// <summary>A rounded bubble with a tail toward the Drop; a say types on, then fades.</summary>
    static void DrawBubble(Graphics g, BuddyScene sc, RenderKit kit, SpeechBubble b, PointD center)
    {
        var th = kit.Theme;
        var s = (float)sc.Scale;
        var opacity = b.Opacity(sc.Time);
        if (opacity <= 0.01)
        {
            return;
        }
        var font = kit.Regular(BubblePx * s);
        var lines = kit.Wrap(g, b.Text, font, 216 * s, 4);
        var lineH = font.GetHeight(g);
        var textW = lines.Max(l => kit.Measure(g, l, font).Width);
        var caret = b.IsSay ? 0 : 4 * s;
        var tail = 8 * s;
        var w = textW + caret + 24 * s + tail;
        var h = lines.Count * lineH + 18 * s;
        var left = sc.BubbleOnLeft ? (float)center.X - 16 * s - w : (float)center.X + 16 * s;
        var top = (float)center.Y - 6 * s - h / 2 - 4 * s * (float)(1 - opacity);
        var outer = new RectangleF(left, top, w, h);
        var radius = Math.Min(14 * s, h / 2);
        var body = sc.BubbleOnLeft ? new RectangleF(left, top, w - tail, h) : new RectangleF(left + tail, top, w - tail, h);
        using (var path = BubblePath(outer, radius, sc.BubbleOnLeft, tail, s))
        {
            kit.Surface(g, path, body, radius, s, opacity);
        }
        var x = left + 12 * s + (sc.BubbleOnLeft ? 0 : tail);
        var y = top + 9 * s;
        var budget = b.Visible(sc.Time);
        var color = Gfx.Alpha(b.IsSay ? th.Ink : th.Ink2, opacity);
        var lastEnd = x;
        foreach (var line in lines)
        {
            if (budget <= 0)
            {
                break;
            }
            var shown = line.Length <= budget ? line : line[..budget];
            budget -= line.Length + 1;
            kit.Text(g, shown, font, color, x, y);
            lastEnd = x + kit.Measure(g, shown, font).Width;
            y += lineH;
        }
        if (!b.IsSay && sc.Time % 1 < 0.5)
        {
            using var caretBrush = new SolidBrush(Gfx.Alpha(th.Canopy, opacity));
            g.FillRectangle(caretBrush, lastEnd + 1 * s, y - lineH + 2 * s, 1.5f * s, 15 * s);
        }
    }

    static GraphicsPath BubblePath(RectangleF r, float radius, bool tailOnRight, float tail, float s)
    {
        var rect = tailOnRight ? new RectangleF(r.X, r.Y, r.Width - tail, r.Height) : new RectangleF(r.X + tail, r.Y, r.Width - tail, r.Height);
        var d = 2 * radius;
        var cy = r.Y + r.Height / 2;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        if (tailOnRight)
        {
            Gfx.AddQuad(path, new PointF(rect.Right - 1 * s, cy - 5 * s), new PointF(rect.Right + 2 * s, cy - 1 * s), new PointF(r.Right, cy));
            Gfx.AddQuad(path, new PointF(r.Right, cy), new PointF(rect.Right + 2 * s, cy + 1 * s), new PointF(rect.Right - 1 * s, cy + 5 * s));
        }
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        if (!tailOnRight)
        {
            Gfx.AddQuad(path, new PointF(rect.X + 1 * s, cy + 5 * s), new PointF(rect.X - 2 * s, cy + 1 * s), new PointF(r.X, cy));
            Gfx.AddQuad(path, new PointF(r.X, cy), new PointF(rect.X - 2 * s, cy - 1 * s), new PointF(rect.X + 1 * s, cy - 5 * s));
        }
        path.CloseFigure();
        return path;
    }
}
