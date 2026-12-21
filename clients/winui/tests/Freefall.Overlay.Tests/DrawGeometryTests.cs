using System.Drawing;
using Freefall.Core.Protocol;
using Freefall.Overlay.Marks;

namespace Freefall.Overlay.Tests;

public sealed class DrawGeometryTests
{
    // A 1000x500 frame of a 2000x1000 display region at (100, 50): two pixels per frame pixel.
    static readonly FrameMapping Map = new(100, 50, 2000, 1000, 1000, 500);

    static DrawSpec Spec(string line) => ((DrawLine)DrawParser.Parse(line, Map.FrameWidth, Map.FrameHeight).Line!).Spec;

    static void Near(double expected, double actual, double tol = 1e-6) => Assert.InRange(actual, expected - tol, expected + tol);

    [Fact]
    public void Box_lands_on_its_frame_pixels()
    {
        var p = DrawGeometry.Place(Spec("box 10 20 30 40"), Map)!;
        Assert.Equal(new RectD(120, 90, 60, 80), p.Rect);
        Assert.Equal(new PointD(150, 170), p.Anchor);
    }

    [Fact]
    public void Shapes_map_through_the_frame()
    {
        var circle = DrawGeometry.Place(Spec("circle 100 100 10"), Map)!;
        Assert.Equal(new RectD(301 - 20, 251 - 20, 40, 40), circle.Rect);

        var arrow = DrawGeometry.Place(Spec("arrow 0 0 10 0"), Map)!;
        Assert.Equal([new PointD(101, 51), new PointD(121, 51)], arrow.Points);
        Assert.Equal(new PointD(101, 51), arrow.Anchor);

        var pen = DrawGeometry.Place(Spec("pen 10 10 5 0 0 5"), Map)!;
        Assert.Equal([new PointD(121, 71), new PointD(131, 71), new PointD(131, 81)], pen.Points);

        var step = DrawGeometry.Place(Spec("step 1 50 50"), Map, scale: 1.5)!;
        Assert.Equal(new PointD(201, 151), step.Anchor);
        Assert.Equal(26 * 1.5, step.Rect.W);

        Assert.Null(DrawGeometry.Place(Spec("answer \"free\""), Map));
        Assert.Null(DrawGeometry.Place(Spec("box 1 1 2 2"), null));
    }

    [Fact]
    public void Negative_origins_on_a_left_monitor()
    {
        var left = new FrameMapping(-1920, -200, 1920, 1080, 1920, 1080);
        var p = DrawGeometry.Place(((DrawLine)DrawParser.Parse("box 0 0 100 50", 1920, 1080).Line!).Spec, left)!;
        Assert.Equal(new RectD(-1920, -200, 100, 50), p.Rect);
    }

    [Fact]
    public void Element_marks_follow_the_element_rect()
    {
        var el = DrawGeometry.ElementRect(new MarkElement(3, "button", 100, 100, 50, 20), Map);
        Assert.Equal(new RectD(300, 250, 100, 40), el);
        const double s = 1.25;
        Assert.Equal(el.Inflate(5, 5), DrawGeometry.Place(Spec("box #3"), Map, el, null, s)!.Rect);
        Assert.Equal(new PointD(el.MidX, el.Bottom + 6 * s), DrawGeometry.Place(Spec("label #3 \"x\""), Map, el, null, s)!.Anchor);
        Assert.Equal(new PointD(el.Right + 12 * s, el.Top), DrawGeometry.Place(Spec("card #3 \"x\""), Map, el, null, s)!.Anchor);
        Assert.Equal(new PointD(el.Left - 4 * s, el.MidY), DrawGeometry.Place(Spec("step 1 #3"), Map, el, null, s)!.Anchor);
        var circle = DrawGeometry.Place(Spec("circle #3"), Map, el, null, s)!;
        Near(Math.Sqrt(100 * 100 + 40 * 40) / 2 + 4 * s, circle.Rect.W / 2);

        var arrow = DrawGeometry.Place(Spec("arrow #3"), Map, el, new RectD(0, 0, 2000, 1200), s)!;
        var (a, b) = (arrow.Points[0], arrow.Points[1]);
        Assert.False(el.Contains(a));
        Assert.True(a.X < el.Left && a.Y < el.Top, "comes in from the up-left first");
        Near(el.Inflate(6 * s, 6 * s).Top, b.Y, 1e-6);
        Assert.InRange(b.X, el.Left - 6 * s, el.Right + 6 * s);
    }

    [Fact]
    public void Arrow_to_an_element_in_a_corner_comes_from_inside_the_display()
    {
        var bounds = new RectD(0, 0, 1000, 800);
        var el = new RectD(5, 5, 40, 20);
        var (a, _) = DrawGeometry.ArrowToElement(el, bounds, 1);
        Assert.True(bounds.Inflate(-12, -12).Contains(a));
        Assert.True(a.X > el.Right && a.Y > el.Bottom);
    }

    [Fact]
    public void Edge_point_stops_at_the_rect()
    {
        var r = new RectD(0, 0, 100, 100);
        Assert.Equal(new PointD(100, 50), DrawGeometry.EdgePoint(r, new PointD(300, 50), r.Center));
        Assert.Equal(r.Center, DrawGeometry.EdgePoint(r, r.Center, r.Center));
    }

    [Fact]
    public void Cards_prefer_right_then_left_then_below_then_clamp()
    {
        var bounds = new RectD(0, 0, 1000, 800);
        var size = new SizeD(200, 100);
        var right = DrawGeometry.PlaceCard(size, new RectD(100, 200, 50, 50), bounds);
        Assert.Equal(new RectD(164, 200, 200, 100), right);
        var left = DrawGeometry.PlaceCard(size, new RectD(850, 200, 50, 50), bounds);
        Assert.Equal(850 - 14 - 200, left.X);
        var below = DrawGeometry.PlaceCard(new SizeD(300, 100), new RectD(300, 200, 500, 50), bounds);
        Assert.Equal((300.0, 264.0), (below.X, below.Y));
        var corner = DrawGeometry.PlaceCard(size, null, bounds);
        Assert.Equal(new RectD(1000 - 16 - 200, 40, 200, 100), corner);
        // Clamped inside the margins: never above the top inset, never past the bottom margin.
        var clamped = DrawGeometry.PlaceCard(size, new RectD(100, 780, 10, 10), bounds);
        Assert.Equal(800 - 16 - 100, clamped.Y);
        var high = DrawGeometry.PlaceCard(size, new RectD(100, 0, 10, 10), bounds, scale: 2);
        Assert.Equal(80, high.Y);
        // A display with a negative origin.
        var neg = DrawGeometry.PlaceCard(size, null, new RectD(-1920, 0, 1920, 1080));
        Assert.Equal(-16 - 200, neg.X);
    }

    [Fact]
    public void Label_goes_beside_else_below_else_above()
    {
        var size = new SizeD(80, 22);
        var box = new DrawPlacement(new RectD(100, 100, 50, 30));
        var bounds = new RectD(0, 0, 1000, 800);
        Assert.Equal(new PointD(150 + 10 + 40, 115 - 11), DrawGeometry.LabelAnchor(DrawShape.Box, box, size, bounds, 1));
        var edge = new DrawPlacement(new RectD(900, 100, 50, 30));
        Assert.Equal(new PointD(925, 138), DrawGeometry.LabelAnchor(DrawShape.Box, edge, size, bounds, 1));
        var corner = new DrawPlacement(new RectD(900, 760, 50, 30));
        Assert.Equal(new PointD(925, 760 - 22 - 8), DrawGeometry.LabelAnchor(DrawShape.Box, corner, size, bounds, 1));
        var arrow = new DrawPlacement(new RectD(0, 0, 0, 0), [new PointD(10, 300), new PointD(200, 100)]);
        Assert.Equal(new PointD(10, 308), DrawGeometry.LabelAnchor(DrawShape.Arrow, arrow, size, bounds, 1));
    }

    [Fact]
    public void Arrows_bend_up_unless_straight()
    {
        var c = DrawGeometry.ArrowControl(new PointD(0, 100), new PointD(200, 100), false)!.Value;
        Assert.True(c.Y < 100);
        Near(100 - 40, c.Y);
        Assert.Null(DrawGeometry.ArrowControl(new PointD(0, 100), new PointD(200, 100), true));
        var far = DrawGeometry.ArrowControl(new PointD(0, 0), new PointD(2000, 0), false, 1.5)!.Value;
        Near(-80 * 1.5, far.Y);
        var angle = DrawGeometry.HeadAngle(new PointD(0, 0), new PointD(10, 0), null);
        var (l, r) = DrawGeometry.HeadCorners(new PointD(10, 0), angle, 14);
        Assert.True(l.X < 10 && r.X < 10);
        Near(-l.Y, r.Y);
    }

    [Fact]
    public void Smoothing_passes_through_every_point()
    {
        PointD[] pts = [new(0, 0), new(10, 10), new(20, 0), new(30, 10)];
        var segs = Smooth.Segments(pts);
        Assert.Equal(3, segs.Count);
        Assert.Equal(pts[1..], segs.Select(s => s.End));
        var sampled = Smooth.Sample(pts, 8);
        Assert.Equal(pts[0], sampled[0]);
        Assert.Equal(pts[^1], sampled[^1]);
        Assert.Equal(1 + 3 * 8, sampled.Count);
        Assert.Contains(pts[2], sampled);
    }

    [Fact]
    public void Polylines_walk_by_length()
    {
        PointD[] pts = [new(0, 0), new(100, 0), new(100, 100)];
        Assert.Equal(200, Polyline.Length(pts));
        Assert.Equal(new PointD(100, 0), Polyline.PointAt(pts, 0.5));
        Assert.Equal(new PointD(100, 50), Polyline.PointAt(pts, 0.75));
        Assert.Equal(pts[^1], Polyline.PointAt(pts, 2));
        var half = Polyline.Trim(pts, 0.25);
        Assert.Equal([new PointD(0, 0), new PointD(50, 0)], half);
        Assert.Same(pts, Polyline.Trim(pts, 1));
        Assert.Equal(200 / 700.0, Polyline.Duration(pts, 700), 9);
        Assert.Equal(0.2, Polyline.Duration(pts, 4000));
        Assert.Equal(6, Polyline.Duration([new(0, 0), new(100000, 0)], 700));
        Assert.Equal(0, DrawGeometry.DistanceTo(pts, new PointD(50, 0)));
        Assert.Equal(5, DrawGeometry.DistanceTo(pts, new PointD(105, 50)));
    }

    [Fact]
    public void Outlines_close_boxes_and_circles()
    {
        var box = DrawGeometry.Outline(Spec("box 10 10 50 20"), DrawGeometry.Place(Spec("box 10 10 50 20"), Map)!, 1)!;
        Assert.True(box.Closed);
        Assert.Equal(box.Points[0], box.Points[^1]);
        var circle = DrawGeometry.Outline(Spec("circle 50 50 10"), DrawGeometry.Place(Spec("circle 50 50 10"), Map)!, 1)!;
        Assert.Equal(73, circle.Points.Count);
        Near(circle.Points[0].Y, DrawGeometry.Place(Spec("circle 50 50 10"), Map)!.Rect.Top, 1e-9);
        Assert.Null(DrawGeometry.Outline(Spec("label 1 1 \"x\""), new DrawPlacement(default), 1));
    }

    [Fact]
    public void Cover_rect_includes_badges_and_text()
    {
        var p = new DrawPlacement(new RectD(100, 100, 10, 10), null, new PointD(300, 300));
        Assert.True(DrawGeometry.CoverRect(p, DrawShape.Label, 1).Contains(new PointD(310, 310)));
        Assert.Equal(new RectD(96, 96, 18, 18), DrawGeometry.CoverRect(p, DrawShape.Box, 1));
    }

    [Fact]
    public void Colours_by_name_or_hex()
    {
        Assert.Equal(Color.FromArgb(255, 0xFF, 0x3B, 0x30), DrawColor.Parse("red"));
        Assert.Equal(Color.FromArgb(255, 0x12, 0x34, 0x56), DrawColor.Parse("#123456"));
        Assert.Equal(Color.FromArgb(0x80, 0x12, 0x34, 0x56), DrawColor.Parse("#12345680"));
        Assert.Equal(DrawLimits.MinAlpha, DrawColor.Parse("#12345601")!.Value.A);
        Assert.Null(DrawColor.Parse("nope"));
        Assert.Equal(DrawColor.Default, DrawColor.Resolve(null));
    }

    [Fact]
    public void Answer_markdown_blocks_and_inline_runs()
    {
        var blocks = AnswerBlock.Parse("# Title\nOne line\nsame para\n\n- a\n* b\n2) two\n---\n```\ncode\n  more\n```");
        Assert.Equal(
            [AnswerBlockKind.Heading, AnswerBlockKind.Paragraph, AnswerBlockKind.Bullet, AnswerBlockKind.Bullet, AnswerBlockKind.Numbered, AnswerBlockKind.Rule, AnswerBlockKind.Code],
            blocks.Select(b => b.Kind));
        Assert.Equal("One line same para", blocks[1].Text);
        Assert.Equal(2, blocks[4].Number);
        Assert.Equal("code\n  more", blocks[6].Text);

        var runs = InlineMarkdown.Parse("Open **Settings** then `cmd` and *this* snake_case_name");
        Assert.Contains(new TextRun("Settings", RunStyle.Bold), runs);
        Assert.Contains(new TextRun("cmd", RunStyle.Code), runs);
        Assert.Contains(new TextRun("this", RunStyle.Italic), runs);
        Assert.Equal("Open Settings then cmd and this snake_case_name", InlineMarkdown.Plain("Open **Settings** then `cmd` and *this* snake_case_name"));
    }
}
