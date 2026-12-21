using System.Text.Json;
using Freefall.Core.Interop;
using Freefall.Core.Protocol;
using Freefall.Overlay.Companion;
using Freefall.Overlay.Marks;

namespace Freefall.Overlay.Tests;

public sealed class MarkPipelineTests
{
    // One 1920x1080 display at 150 %, a frame of it at half size.
    static readonly FrameMapping Map = new(0, 0, 1920, 1080, 960, 540);

    sealed class Host : IMarkHost
    {
        public double Now { get; set; } = 10;

        PointD _pointer = new(800, 600);

        public PointD Pointer
        {
            get => Broken ? throw new InvalidOperationException("no pointer") : _pointer;
            set => _pointer = value;
        }

        public bool Broken { get; set; }

        public IReadOnlyList<DisplayInfo> Displays { get; } =
            [new DisplayInfo(1, new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 1.5)];

        public bool DrawingPaused { get; set; }

        /// <summary>What the lookup answers; null keeps it waiting (see <see cref="Waiting"/>).</summary>
        public PasswordFields? Fields { get; set; } = new([], null);

        public List<(int X, int Y)> Lookups { get; } = [];

        public List<Action> Waiting { get; } = [];

        public List<(string Cmd, bool Ok, string? Error)> Done { get; } = [];

        public List<string> Logs { get; } = [];

        public void FindPasswordFields(int x, int y, Action<PasswordFields> done)
        {
            Lookups.Add((x, y));
            if (Fields is { } f)
            {
                done(f);
            }
            else
            {
                Waiting.Add(() => done(new PasswordFields([], null)));
            }
        }

        public void MarkDone(string cmdId, bool ok, string? error) => Done.Add((cmdId, ok, error));

        public void Log(string line) => Logs.Add(line);

        public void Changed()
        {
        }
    }

    readonly Host _host = new();
    readonly DrawStore _store = new();
    readonly BuddyModel _buddy = new(new PointD(800, 600), 1.5, 10);
    readonly MarkPipeline _marks;
    int _n;

    public MarkPipelineTests() => _marks = new MarkPipeline(_store, _buddy, _host);

    (string Cmd, bool Ok, string? Error) Mark(string line, FrameMapping? map = null, MarkElement? element = null, bool noMap = false)
    {
        var cmd = (++_n).ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
        var verb = line.Split(' ')[0].ToLowerInvariant();
        _marks.Handle(new MarkRequest(cmd, line, verb, 1, noMap ? null : map ?? Map, element, "dry-run"));
        return Assert.Single(_host.Done, d => d.Cmd == cmd);
    }

    [Fact]
    public void A_shown_mark_is_acknowledged_once()
    {
        Assert.Equal((true, (string?)null), (Mark("box 10 10 100 50 \"Save\" @save").Ok, (string?)null));
        var item = Assert.Single(_store.Items);
        Assert.Equal(new RectD(20, 20, 200, 100), item.Place.Rect);
        Assert.Equal(1.5, item.Scale);
        Assert.Equal(_host.Displays[0].WorkArea, item.Home);
        Assert.Single(_host.Lookups);
        Assert.Equal(_host.Done.Count, _n);
    }

    [Theory]
    [InlineData("box 1 2", "bad_command: box needs X Y W H or #N")]
    [InlineData("click 10 10", "bad_command: 'click' is not a draw or point line")]
    [InlineData("box 950 10 100 50", "bad_command: box 950,10 100x50 runs outside screenshot")]
    public void Bad_lines_are_refused(string line, string error) => Assert.Equal((false, error), (Mark(line).Ok, Mark(line).Error));

    [Fact]
    public void Paused_drawing_refuses_new_marks_but_clear_and_erase_still_work()
    {
        _host.DrawingPaused = true;
        Assert.Equal(MarkPipeline.PausedRefusal, Mark("circle 100 100 20").Error);
        Assert.True(Mark("clear").Ok);
        Assert.True(Mark("erase @x").Ok);
        // A point just flies the companion.
        Assert.True(Mark("point 100 100 \"here\"").Ok);
        Assert.Empty(_store.Items);
        Assert.True(_buddy.Flying);
    }

    [Fact]
    public void Marks_that_need_a_frame_refuse_without_one()
    {
        Assert.Equal("no_frame_mapping", Mark("box 1 1 10 10", noMap: true).Error);
        Assert.Equal("no_frame_mapping", Mark("erase 1 1 10 10", noMap: true).Error);
        Assert.Equal("no_frame_mapping", Mark("point 5 5", noMap: true).Error);
        Assert.Equal("no_frame_mapping", Mark("box #3", noMap: true).Error);
        Assert.True(Mark("clear", noMap: true).Ok);
        Assert.True(Mark("erase @gone", noMap: true).Ok);
        Assert.True(Mark("answer \"free\"", noMap: true).Ok);
        Assert.Equal("stale_target", Mark("box #3").Error);
    }

    [Fact]
    public void Never_over_a_password_field()
    {
        _host.Fields = new PasswordFields([[30, 30, 50, 20]], null);
        Assert.Equal(MarkPipeline.SecureRefusal, Mark("box 10 10 100 50").Error);
        Assert.Equal(MarkPipeline.SecureRefusal, Mark("label 20 20 \"Your name\"").Error);
        Assert.True(Mark("box 400 300 20 20").Ok);
        Assert.Single(_store.Items);
        // The lookup is centred on the mark.
        Assert.Equal((120, 70), _host.Lookups[0]);
    }

    [Fact]
    public void A_lookup_that_timed_out_lets_the_drawing_through_any_other_failure_refuses()
    {
        _host.Fields = new PasswordFields([], "UI Automation timeout after 300 ms");
        Assert.True(Mark("box 10 10 100 50").Ok);
        Assert.Contains(_host.Logs, l => l.Contains("timed out", StringComparison.Ordinal));
        _host.Fields = new PasswordFields([], "no answer");
        Assert.Equal(MarkPipeline.SecureRefusal, Mark("box 10 10 100 50").Error);
    }

    [Fact]
    public void Waiting_lookups_are_answered_once_even_when_the_overlay_closes()
    {
        _host.Fields = null;
        _marks.Handle(new MarkRequest("a", "box 1 1 10 10", "box", 1, Map, null, "drive"));
        _marks.Handle(new MarkRequest("b", "box 1 1 10 10", "box", 1, Map, null, "drive"));
        Assert.Empty(_host.Done);
        Assert.Equal(2, _marks.Pending);
        _host.Waiting[0]();
        Assert.Equal(("a", true, (string?)null), Assert.Single(_host.Done));
        _host.DrawingPaused = true;
        _marks.CompleteAll();
        _host.Waiting[1]();
        Assert.Equal(2, _host.Done.Count);
        Assert.False(_host.Done[1].Ok);
        Assert.Equal(0, _marks.Pending);
    }

    [Fact]
    public void A_failure_inside_still_answers_once()
    {
        _host.Broken = true;
        Assert.Equal("bad_command: no pointer", Mark("answer \"x\"").Error);
        Assert.Equal(0, _marks.Pending);
    }

    [Fact]
    public void Paused_while_looking_is_still_refused()
    {
        _host.Fields = null;
        _marks.Handle(new MarkRequest("a", "box 1 1 10 10", "box", 1, Map, null, "drive"));
        _host.DrawingPaused = true;
        _host.Waiting[0]();
        Assert.Equal(MarkPipeline.PausedRefusal, Assert.Single(_host.Done).Error);
    }

    [Fact]
    public void Limits_refuse_with_draw_limit()
    {
        for (var i = 0; i < 8; i++)
        {
            Assert.True(Mark($"circle 100 100 10 keep @k{i}").Ok);
        }
        Assert.StartsWith("draw_limit", Mark("circle 100 100 10 keep @k9").Error, StringComparison.Ordinal);
        Assert.True(Mark("circle 100 100 10 keep @k3").Ok);
        Assert.Equal(8, _store.Kept);
    }

    [Fact]
    public void Erase_by_id_and_by_rect_and_clear()
    {
        Mark("box 10 10 50 50 @a");
        Mark("box 300 300 50 50 @b");
        Mark("box 600 300 50 50");
        Assert.True(Mark("erase @a").Ok);
        Assert.Equal(2, _store.Count);
        Assert.True(Mark("erase 290 290 20 20").Ok);
        Assert.Single(_store.Items);
        Assert.True(Mark("clear").Ok);
        Assert.Empty(_store.Items);
    }

    [Fact]
    public void Element_marks_use_the_element_rect()
    {
        var el = new MarkElement(4, "button", 100, 100, 40, 20);
        Assert.True(Mark("box #4 \"Save\"", element: el).Ok);
        Assert.Equal(new RectD(200 - 6, 200 - 6, 80 + 12, 40 + 12), Assert.Single(_store.Items).Place.Rect);
        Assert.True(_store.Items[0].OnElement);
    }

    [Fact]
    public void A_free_answer_needs_no_lookup_and_sits_on_the_pointer_display()
    {
        Assert.True(Mark("answer \"## Done\\n- one\"").Ok);
        Assert.Empty(_host.Lookups);
        var item = Assert.Single(_store.Items);
        Assert.True(item.Kept);
        Assert.Equal(_host.Pointer, item.Place.Anchor);
    }

    [Fact]
    public void Point_flies_the_companion_and_labels_below()
    {
        Assert.True(Mark("point 100 100 \"Search\"").Ok);
        Assert.True(_buddy.Flying);
        var label = Assert.Single(_store.Items);
        Assert.Equal(DrawShape.Label, label.Spec.Shape);
        Assert.Equal(201 + 70 * 1.5, label.Place.Anchor.Y, 9);

        Assert.True(Mark("point #4 \"Save\"", element: new MarkElement(4, "button", 300, 300, 40, 20)).Ok);
        Assert.Equal(3, _store.Count);
        Assert.Contains(_store.Items, i => i.Spec.Shape == DrawShape.Box);

        Assert.True(Mark("point 50 50").Ok);
        Assert.Equal(3, _store.Count);
    }

    [Fact]
    public void Ink_waits_for_the_companion_to_reach_the_pen()
    {
        Assert.True(Mark("pen 400 200 50 0 0 50").Ok);
        var pen = Assert.Single(_store.Items);
        Assert.True(pen.Start > _host.Now);
        Assert.Equal(Polyline.Duration(pen.Place.Points, 700 * 1.5), pen.DrawTime, 9);
        Assert.True(Mark("stroke 10 10 100 100 speed=fast").Ok);
        Assert.Equal(Polyline.Duration(_store.Items[1].Place.Points, 1600 * 1.5), _store.Items[1].DrawTime, 9);
    }

    [Fact]
    public void Version_one_ink_draws_for_its_time_to_live()
    {
        static InkDraw Ink(string shape, string json, int? ttl = null) =>
            new(shape, JsonDocument.Parse(json).RootElement.Clone(), "#4285ff", ttl);
        _marks.HandleInk(Ink("rect", """{"x":10,"y":10,"w":40,"h":20}""", 1200), Map);
        var rect = Assert.Single(_store.Items);
        Assert.Equal(InkStyle.Dashed, rect.Style);
        Assert.Equal(_host.Now + 0.4, rect.Until, 9);
        _marks.HandleInk(Ink("circle", """{"x":10,"y":10,"r":5}"""), Map);
        Assert.Equal(DrawShape.Ellipse, _store.Items[1].Spec.Shape);
        Assert.Equal(20, _store.Items[1].Place.Rect.W, 9);
        _marks.HandleInk(Ink("arrow", """{"x":10,"y":10,"x2":100,"y2":50}"""), Map);
        Assert.Equal(DrawShape.Arrow, _store.Items[2].Spec.Shape);
        _marks.HandleInk(Ink("text", """{"x":10,"y":10,"text":"hi"}"""), Map);
        Assert.Equal("hi", _store.Items[3].Spec.Text);
        _marks.HandleInk(Ink("rect", """{"x":10}"""), null);
        Assert.Equal(4, _store.Count);
        _marks.HandleInk(Ink("clear", "{}"), null);
        Assert.Empty(_store.Items);
    }
}
