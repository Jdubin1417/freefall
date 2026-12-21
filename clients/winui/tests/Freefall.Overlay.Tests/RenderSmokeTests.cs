using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Freefall.Core.Protocol;
using Freefall.Overlay.Companion;
using Freefall.Overlay.Marks;
using Freefall.Overlay.Rendering;

namespace Freefall.Overlay.Tests;

/// <summary>Draws the companion (every state), the confirmation pill and a set of drawings into
/// bitmaps (no window) with the same renderers the overlay windows use, and saves PNGs for a look.</summary>
public sealed class RenderSmokeTests
{
    static readonly string ShotDir = Path.Combine(@"C:\ffart", "overlay-shots");

    static Bitmap NewSurface(int w, int h) => new(w, h, PixelFormat.Format32bppPArgb);

    static Graphics Begin(Bitmap bmp)
    {
        var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        Gfx.Prepare(g);
        return g;
    }

    static void Save(Bitmap bmp, string name)
    {
        Directory.CreateDirectory(ShotDir);
        bmp.Save(Path.Combine(ShotDir, name), ImageFormat.Png);
    }

    /// <summary>A sheet with each tile composited over a backdrop, for a human look.</summary>
    static Bitmap Sheet(IReadOnlyList<Bitmap> tiles, Color backdrop, bool gradient)
    {
        var w = tiles.Max(t => t.Width);
        var h = tiles.Sum(t => t.Height);
        var sheet = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(sheet);
        if (gradient)
        {
            using var brush = new LinearGradientBrush(new Rectangle(0, 0, w, h), Color.FromArgb(0x9F, 0xB8, 0xE8), Color.FromArgb(0xF0, 0xC0, 0x9C), 90f);
            g.FillRectangle(brush, 0, 0, w, h);
        }
        else
        {
            g.Clear(backdrop);
        }
        var y = 0;
        foreach (var t in tiles)
        {
            g.DrawImage(t, 0, y, t.Width, t.Height);
            y += t.Height;
        }
        return sheet;
    }

    static int Opaque(Bitmap bmp)
    {
        var n = 0;
        for (var y = 0; y < bmp.Height; y += 2)
        {
            for (var x = 0; x < bmp.Width; x += 2)
            {
                if (bmp.GetPixel(x, y).A > 0)
                {
                    n++;
                }
            }
        }
        return n;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuddyStatesAndConfirmPill(bool dark)
    {
        const double s = 1.5;
        using var kit = new RenderKit { Theme = dark ? Theme.Dark : Theme.Light };
        var tiles = new List<Bitmap>();
        try
        {
            var w = (int)Math.Ceiling(BuddyLayout.Width * s);
            var h = (int)Math.Ceiling(BuddyLayout.Height * s);
            var tip = BuddyLayout.TipLocal(s);
            (BuddyState State, string Text, double Time)[] states =
            [
                (BuddyState.Idle, "", 0),
                (BuddyState.Listening, "Listening", 0.3),
                (BuddyState.Thinking, "Thinking", 0.45),
                (BuddyState.Working, "Clicking Search", 0),
                (BuddyState.Waiting, "Waiting for you", 0),
                (BuddyState.Paused, "Paused", 0),
                (BuddyState.Error, "Can't find Search", 0),
                (BuddyState.Done, "Done", 0),
            ];
            foreach (var (state, text, time) in states)
            {
                var bmp = NewSurface(w, h);
                using (var g = Begin(bmp))
                {
                    var hits = BuddyRenderer.Render(g, new BuddyScene
                    {
                        Scale = s,
                        Tip = tip,
                        State = state,
                        Time = time,
                        MicLevel = state == BuddyState.Listening ? 0.6 : 0,
                        LabelText = text,
                        BurstAge = state == BuddyState.Done ? 0.25 : null,
                        Bubble = state == BuddyState.Working ? new SpeechBubble("I'm opening the Search box for you now.", true, -1.2) : null,
                        NoticeClickable = state == BuddyState.Error,
                    }, kit);
                    if (state != BuddyState.Idle)
                    {
                        Assert.Contains(hits, x => x.Id == BuddyRenderer.Stop);
                    }
                }
                Assert.True(Opaque(bmp) > 50, $"{state} drew nothing");
                Assert.Equal(0, bmp.GetPixel(0, 0).A);
                Save(bmp, $"buddy-{state.ToString().ToLowerInvariant()}-{(dark ? "dark" : "light")}.png");
                tiles.Add(bmp);
            }

            var pill = NewSurface(w, h);
            using (var g = Begin(pill))
            {
                var hits = BuddyRenderer.Render(g, new BuddyScene
                {
                    Scale = s,
                    Tip = tip,
                    State = BuddyState.Waiting,
                    Time = 2.2,
                    Confirm = new ConfirmView("c1", "Press Search", 10, 0),
                    LabelText = "Waiting for you",
                    Hover = BuddyRenderer.Now,
                }, kit);
                Assert.Contains(hits, x => x.Id == BuddyRenderer.Cancel);
                Assert.Contains(hits, x => x.Id == BuddyRenderer.Now);
                Assert.DoesNotContain(hits, x => x.Id == BuddyRenderer.Stop);
            }
            Save(pill, $"confirm-pill-{(dark ? "dark" : "light")}.png");
            tiles.Add(pill);

            // The pill alone, as it shows when the companion is hidden.
            var alone = NewSurface(w, h);
            using (var g = Begin(alone))
            {
                BuddyRenderer.Render(g, new BuddyScene
                {
                    Scale = s,
                    Tip = tip,
                    State = BuddyState.Waiting,
                    ShowDrop = false,
                    Time = 0.5,
                    Confirm = new ConfirmView("c2", "Delete 3 files in Downloads and empty the bin", 3, 0),
                }, kit);
            }
            tiles.Add(alone);

            using var sheet = Sheet(tiles, dark ? Color.FromArgb(0x1B, 0x1C, 0x21) : Color.White, gradient: !dark);
            Save(sheet, $"sheet-buddy-{(dark ? "dark" : "light")}.png");
        }
        finally
        {
            tiles.ForEach(t => t.Dispose());
        }
    }

    [Fact]
    public void Drawings()
    {
        const double s = 1.25;
        var display = new RectD(0, 0, 1600, 1000);
        var map = new FrameMapping(0, 0, 1600, 1000, 1280, 800);
        var store = new DrawStore();
        var t0 = 0.0;
        void Add(string line, bool hover = false, MarkElement? el = null)
        {
            var parsed = DrawParser.Parse(line, map.FrameWidth, map.FrameHeight);
            Assert.True(parsed.Ok, $"{line}: {parsed.Error}");
            var spec = ((DrawLine)parsed.Line!).Spec;
            RectD? elRect = el is null ? null : DrawGeometry.ElementRect(el, map);
            var place = DrawGeometry.Place(spec, map, elRect, display, s) ?? new DrawPlacement(new RectD(1200, 100, 0, 0), null, new PointD(1200, 100));
            var drawTime = spec.Shape.Paced() ? Polyline.Duration(place.Points, DrawLimits.DefaultSpeed(spec.Shape) * s) : 0.45;
            Assert.True(store.TryAdd(new DrawItem(spec, place, t0, s, drawTime) { OnElement = el is not null, Home = display }, out _, out var err), err);
        }
        Add("box 80 80 220 60 \"Save button\" @save");
        Add("circle 520 110 40 red");
        Add("ellipse 640 70 160 80 color=#AF52DEFF");
        Add("arrow 120 330 300 220 \"Click here\" orange");
        Add("arrow 420 330 560 250 straight width=5 green");
        Add("line 620 300 820 300 color=gray");
        Add("stroke 80 420 140 380 200 440 260 390 320 430");
        Add("pen 400 400 40 -20 40 30 40 -25 40 20");
        Add("marker 600 420 160 0");
        Add("step 1 1000 420 \"Open the menu\"");
        Add("step 2 #4 \"Pick Settings\"", el: new MarkElement(4, "button", 1000, 520, 120, 32));
        Add("label 160 520 \"Your downloads\" icon=star.fill");
        Add("text 420 520 \"Here it is\" pink");
        Add("highlight 600 480 180 70");
        Add("card 160 600 \"Use this field for the city.\\nThe zip code goes below.\" teal");
        Add("answer \"## Steps\\n1. Open **Settings**\\n2. Pick `Display`\\n- Bullets work\\n- *Italic* too\\n\\n```\\ncode block\\n```\"");
        var ink = new DrawItem(new DrawSpec(DrawShape.Box), new DrawPlacement(new RectD(950, 600, 200, 80)), t0, s, 0) { Style = InkStyle.Dashed };
        store.TryAdd(ink, out _, out _);
        var hoverKey = store.Items.First(i => i.Spec.Id == "save").Key;

        using var kit = new RenderKit { Theme = Theme.Light };
        var renderer = new DrawRenderer(kit);
        using var bmp = NewSurface((int)display.W, (int)display.H);
        List<DrawHit> hits;
        using (var g = Begin(bmp))
        {
            hits = renderer.Render(g, new DrawScene { Items = store.Items, Time = 2.5, Bounds = display, Hover = hoverKey });
        }
        Assert.Contains(hits, h => h.Kind == DrawHitKind.Copy);
        Assert.Contains(hits, h => h.Kind == DrawHitKind.Insert);
        Assert.Contains(hits, h => h.Kind == DrawHitKind.Dismiss);
        Assert.Contains(hits, h => h.Kind == DrawHitKind.Close && h.Key == hoverKey);
        Assert.Equal(0, bmp.GetPixel(1599, 999).A);
        Save(bmp, "drawings.png");

        // Mid-animation: shapes partly drawn, a fading one.
        using var mid = NewSurface((int)display.W, (int)display.H);
        using (var g = Begin(mid))
        {
            renderer.Render(g, new DrawScene { Items = store.Items, Time = 0.3, Bounds = display });
        }
        Save(mid, "drawings-mid.png");

        using var light = Sheet([bmp], Color.White, gradient: false);
        Save(light, "sheet-drawings-light.png");
        using var dark = Sheet([bmp], Color.FromArgb(0x20, 0x22, 0x28), gradient: false);
        Save(dark, "sheet-drawings-dark.png");
    }
}
