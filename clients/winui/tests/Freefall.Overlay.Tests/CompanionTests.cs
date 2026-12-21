using Freefall.Core.Overlay;
using Freefall.Overlay.Companion;
using Freefall.Overlay.Marks;

namespace Freefall.Overlay.Tests;

public sealed class FlightTests
{
    [Fact]
    public void Starts_and_ends_where_asked()
    {
        var f = Flight.Plan(new PointD(100, 500), new PointD(900, 300), 10);
        Assert.Equal(new PointD(100, 500), f.Point(0));
        Assert.Equal(new PointD(900, 300), f.Point(1));
        Assert.Equal(new PointD(100, 500), f.Pose(10).Point);
        Assert.Equal(new PointD(900, 300), f.Pose(10 + f.Duration).Point);
        Assert.True(f.Finished(10 + f.Duration));
        Assert.False(f.Finished(10 + f.Duration / 2));
    }

    [Fact]
    public void Arcs_up_the_screen_by_at_most_110_points()
    {
        var f = Flight.Plan(new PointD(0, 500), new PointD(200, 500), 0);
        Assert.Equal(500 - 200 * 0.22, f.Control.Y, 9);
        var leftward = Flight.Plan(new PointD(200, 500), new PointD(0, 500), 0);
        Assert.True(leftward.Control.Y < 500);
        var far = Flight.Plan(new PointD(0, 500), new PointD(3000, 500), 0, 1, 1.5);
        Assert.Equal(500 - 110 * 1.5, far.Control.Y, 9);
        Assert.Equal(Math.Min(1000 * 0.22, 110 * 2.0), Flight.ArcLift(1000, 2), 9);
    }

    [Fact]
    public void Duration_is_clamped_and_scaled_by_speed()
    {
        Assert.Equal(0.55, Flight.FlightDuration(10, 1), 9);
        Assert.Equal(1.2, Flight.FlightDuration(5000, 1), 9);
        Assert.Equal(900 / 900.0, Flight.FlightDuration(900, 1), 9);
        Assert.Equal(1.2 / 0.65, Flight.FlightDuration(5000, Flight.SpeedFactor("slow")), 9);
        Assert.Equal(0.55 / 1.6, Flight.FlightDuration(1, Flight.SpeedFactor("fast")), 9);
        Assert.Equal(1, Flight.SpeedFactor("normal"));
        Assert.Equal(1, Flight.SpeedFactor("anything"));
        // Distances are in points: 1800 px on a 200% display is 900 pt.
        Assert.Equal(1.0, Flight.Plan(new PointD(0, 0), new PointD(1800, 0), 0, 1, 2).Duration, 9);
    }

    [Fact]
    public void Easing_is_symmetric_and_monotonic()
    {
        Assert.Equal(0, Flight.EaseInOutCubic(0));
        Assert.Equal(0.5, Flight.EaseInOutCubic(0.5), 12);
        Assert.Equal(1, Flight.EaseInOutCubic(1));
        var prev = 0.0;
        for (var u = 0.0; u <= 1.0; u += 0.05)
        {
            Assert.Equal(1, Flight.EaseInOutCubic(u) + Flight.EaseInOutCubic(1 - u), 12);
            Assert.True(Flight.EaseInOutCubic(u) >= prev);
            prev = Flight.EaseInOutCubic(u);
        }
    }

    [Fact]
    public void Tilt_scale_and_trail_stay_in_bounds()
    {
        var f = Flight.Plan(new PointD(0, 0), new PointD(1200, 800), 0);
        for (var t = 0.0; t <= f.Duration; t += 0.02)
        {
            var (_, tilt, scale) = f.Pose(t);
            Assert.InRange(tilt, -Flight.MaxTilt, Flight.MaxTilt);
            Assert.InRange(scale, 1, 1.12 + 1e-9);
        }
        var trail = f.Trail(f.Duration / 2);
        Assert.Equal(Flight.TrailSamples, trail.Count);
        Assert.True(trail[0].Alpha > trail[^1].Alpha && trail[0].Size > trail[^1].Size);
        Assert.Empty(f.Trail(f.Duration + 1));
        Assert.Empty(f.Trail(0));
    }
}

public sealed class BuddyModelTests
{
    static readonly PointD Pointer = new(500, 500);

    [Theory]
    [InlineData("Listening", "Listening")]
    [InlineData("Thinking", "Thinking")]
    [InlineData("Working", "Working")]
    [InlineData("Paused", "Paused")]
    [InlineData("Waiting for you", "Waiting")]
    [InlineData("Idle", "Idle")]
    [InlineData("Done", "Idle")]
    [InlineData("something new", "Idle")]
    public void Labels_map_to_states(string label, string state) => Assert.Equal(Enum.Parse<BuddyState>(state), BuddyStates.FromLabel(label));

    [Fact]
    public void Working_shows_its_detail_capped_and_listening_needs_the_microphone()
    {
        var b = new BuddyModel(Pointer);
        b.SetLabel("Working", "Typing the long address into the form now", true, 1);
        Assert.Equal(BuddyState.Working, b.State);
        Assert.Equal("Typing the long address into", b.LabelText);
        Assert.Equal(BuddyModel.WorkingDetailLimit, b.LabelText.Length);
        b.SetLabel("Working", null, true, 1);
        Assert.Equal("Working", b.LabelText);
        b.SetLabel("Listening", null, false, 1);
        Assert.Equal(BuddyState.Idle, b.State);
        Assert.Equal("", b.LabelText);
        b.SetLabel("Listening", null, true, 1);
        Assert.Equal(BuddyState.Listening, b.State);
        b.SetLabel("Thinking", null, true, 1);
        Assert.Equal("Thinking", b.LabelText);
    }

    [Fact]
    public void Error_and_done_go_back_to_idle_after_four_seconds()
    {
        var b = new BuddyModel(Pointer);
        b.ShowError("The application you asked for could not be found anywhere on this PC", 10);
        Assert.Equal(BuddyState.Error, b.State);
        Assert.True(b.LabelText.Length <= BuddyModel.ErrorLimit);
        Assert.EndsWith("…", b.LabelText, StringComparison.Ordinal);
        b.Advance(Pointer, 13.9, 1);
        Assert.Equal(BuddyState.Error, b.State);
        b.Advance(Pointer, 14.1, 1);
        Assert.Equal(BuddyState.Idle, b.State);

        b.Set(BuddyState.Done, null, 20);
        Assert.Equal("Done", b.LabelText);
        Assert.Equal(20, b.BurstStart);
        b.Advance(Pointer, 24.2, 1);
        Assert.Equal(BuddyState.Idle, b.State);
        Assert.Null(b.BurstStart);

        b.SetStopped(30);
        Assert.Equal((BuddyState.Paused, "Stopped"), (b.State, b.LabelText));
        b.Advance(Pointer, 34.5, 1);
        Assert.Equal(BuddyState.Idle, b.State);

        b.Set(BuddyState.Paused, null, 40);
        b.Advance(Pointer, 50, 1);
        Assert.Equal(BuddyState.Paused, b.State);
    }

    [Fact]
    public void It_rests_only_when_nothing_is_happening_or_pending()
    {
        var b = new BuddyModel(Pointer, 1, 0);
        Assert.True(b.Resting(0));
        b.SetLabel("Thinking", null, false, 1);
        Assert.False(b.Resting(1));
        b.ShowError("Model call failed", 2);
        b.Advance(Pointer, 5.9, 1);
        Assert.False(b.Resting(5.9)); // the error stays readable for a moment
        b.Advance(Pointer, 6.1, 1);
        Assert.True(b.Resting(6.1));
        b.RequestConfirm("c1", "Send it", 5, 0, 7);
        Assert.False(b.Resting(7));
        b.CloseConfirm("c1", approved: false, 8);
        b.Say("Here it is", 8);
        Assert.False(b.Resting(8));
        b.ClearBubble();
        b.Point(new PointD(900, 100), 9, 1);
        Assert.False(b.Resting(9));

        b.Settle(new PointD(10, 20), 1);
        Assert.Equal(BuddyModel.Rest(new PointD(10, 20), 1), b.Pose.Tip);
    }

    [Fact]
    public void Notices_keep_their_full_reason_for_a_click()
    {
        var b = new BuddyModel(Pointer);
        b.ShowNotice(Notice.GaveUp("timeout", 5), BuddyState.Error, 1);
        Assert.Equal("Can't reach the brain", b.LabelText);
        Assert.NotNull(b.NoticeFull);
        b.Set(BuddyState.Thinking, null, 2);
        Assert.Null(b.NoticeFull);
        b.ShowNotice(new Notice("Same", "Same"), BuddyState.Error, 3);
        Assert.Null(b.NoticeFull);
    }

    [Fact]
    public void Confirmation_counts_down_from_when_it_was_asked_and_never_approves_itself()
    {
        var b = new BuddyModel(Pointer);
        b.RequestConfirm("c1", "Press Search", 5, 1.5, 100);
        Assert.Equal(BuddyState.Waiting, b.State);
        Assert.Equal(3.5, b.Confirm!.Remaining(100), 9);
        Assert.Equal(4, b.Confirm.Seconds(100));
        Assert.False(b.CloseConfirm("other", true, 101));
        Assert.True(b.CloseConfirm("c1", true, 101));
        Assert.Null(b.Confirm);
        Assert.Equal(BuddyState.Working, b.State);

        b.RequestConfirm("c2", "Delete", 3, 0, 200);
        b.Advance(Pointer, 202.9, 1);
        Assert.NotNull(b.Confirm);
        b.Advance(Pointer, 203.1, 1);
        Assert.Null(b.Confirm);
        Assert.Equal(BuddyState.Idle, b.State);
    }

    [Fact]
    public void Say_types_on_then_fades()
    {
        var bubble = new SpeechBubble("Hello there", true, 10);
        Assert.Equal(0, bubble.Visible(10));
        Assert.Equal(5, bubble.Visible(10 + 0.022 * 5 + 1e-6));
        Assert.Equal(11, bubble.Visible(11));
        var longOne = new SpeechBubble(new string('x', 200), true, 0);
        Assert.Equal(200, longOne.Visible(0.9));
        Assert.True(longOne.Visible(0.45) is > 90 and < 110);
        var typed = Math.Min(0.9, 0.022 * 11);
        var fade = 10 + typed + 3 + 0.04 * 2;
        Assert.Equal(1, bubble.Opacity(fade - 0.01));
        Assert.Equal(0.5, bubble.Opacity(fade + SpeechBubble.Fade / 2), 9);
        Assert.False(bubble.Expired(fade + 0.3));
        Assert.True(bubble.Expired(fade + 0.5));
        Assert.Equal(4, new SpeechBubble("live", false, 0).Visible(0));
    }

    [Fact]
    public void Follows_the_pointer_when_idle_but_not_while_working()
    {
        var b = new BuddyModel(new PointD(0, 0), 1, 0);
        for (var t = 0.016; t < 3; t += 0.016)
        {
            b.Advance(Pointer, t, 1.5);
        }
        var rest = BuddyModel.Rest(Pointer, 1.5);
        Assert.InRange(b.Pose.Tip.DistanceTo(rest), 0, 1);
        Assert.Equal(new PointD(500 + 24 * 1.5, 500 + 20 * 1.5), rest);

        b.Set(BuddyState.Working, null, 3);
        var at = b.Pose.Tip;
        for (var t = 3.0; t < 4; t += 0.016)
        {
            b.Advance(new PointD(100, 100), t, 1);
        }
        Assert.Equal(at, b.Pose.Tip);

        b.FollowPointer = false;
        b.Set(BuddyState.Idle, "", 4);
        b.Advance(new PointD(100, 100), 4.5, 1);
        Assert.Equal(at, b.Pose.Tip);
    }

    [Fact]
    public void Flies_to_targets_lands_with_a_ripple_and_previews_without_one()
    {
        var b = new BuddyModel(Pointer, 1, 0);
        b.Set(BuddyState.Working, null, 0);
        var target = new PointD(1500, 300);
        b.Fly(target, 1, 1);
        Assert.True(b.Flying);
        b.Advance(Pointer, 1.3, 1);
        Assert.NotEqual(target, b.Pose.Tip);
        Assert.NotEmpty(b.Pose.Trail);
        b.Advance(Pointer, 3, 1);
        Assert.Equal(target, b.Pose.Tip);
        Assert.False(b.Flying);
        Assert.Equal(target, b.Ripple!.Value.Point);

        b.Preview(new PointD(200, 200), 10, 1);
        Assert.True(b.Previewing);
        b.Advance(Pointer, 12, 1);
        Assert.Equal(new PointD(200, 200), b.Pose.Tip);
        Assert.Null(b.Ripple);
        b.CancelPreview(Pointer, 12, 1);
        Assert.False(b.Previewing);
        b.Advance(Pointer, 14, 1);
        Assert.Equal(BuddyModel.Rest(Pointer, 1), b.Pose.Tip);
        Assert.Null(b.Ripple);
    }

    [Fact]
    public void A_point_holds_the_drop_where_it_landed()
    {
        var b = new BuddyModel(Pointer, 1, 0);
        var target = new PointD(100, 900);
        b.Point(target, 1, 1, hold: 2);
        for (var t = 1.0; t < 3.4; t += 0.02)
        {
            b.Advance(Pointer, t, 1);
        }
        Assert.Equal(target, b.Pose.Tip);
        for (var t = 4.5; t < 9; t += 0.02)
        {
            b.Advance(Pointer, t, 1);
        }
        Assert.InRange(b.Pose.Tip.DistanceTo(BuddyModel.Rest(Pointer, 1)), 0, 2);
    }

    [Fact]
    public void Traces_ink_like_a_hand_holding_the_pen()
    {
        var b = new BuddyModel(Pointer, 1, 0);
        PointD[] ink = [new(1000, 100), new(1100, 100), new(1100, 200)];
        var delay = b.Trace(ink, 1, 1, 1);
        Assert.True(delay > 0.5);
        var begin = 1 + delay;
        b.Advance(Pointer, begin + 0.25, 1);
        Assert.InRange(b.Pose.Tip.DistanceTo(new PointD(1050, 100)), 0, 1e-6);
        b.Advance(Pointer, begin + 1.1, 1);
        Assert.Equal(ink[^1], b.Pose.Tip);
        b.ReduceMotion = true;
        Assert.Equal(0, b.Trace(ink, 1, 5, 1));
    }

    [Fact]
    public void Reduce_motion_jumps_and_never_breathes()
    {
        var b = new BuddyModel(Pointer, 1, 0) { ReduceMotion = true };
        b.Fly(new PointD(10, 10), 1, 1);
        Assert.Equal(new PointD(10, 10), b.Pose.Tip);
        b.Set(BuddyState.Working, null, 1);
        b.Advance(Pointer, 10, 1);
        Assert.Equal(0, b.Pose.Breath);
    }

    [Fact]
    public void Idle_frames_repaint_only_when_the_look_changes()
    {
        static Rendering.BuddyScene Scene(double breath, double time = 1, BuddyState state = BuddyState.Idle) =>
            new() { Scale = 2, Tip = new PointD(574, 102), Breath = breath, Time = time, State = state };
        static Rendering.BuddyLook Look(Rendering.BuddyScene s, int ox = 0) => Rendering.BuddyLook.Of(s, ox, 0, false);
        Assert.Equal(Look(Scene(0.5)), Look(Scene(0.501, 1.016)));
        Assert.NotEqual(Look(Scene(0.5)), Look(Scene(0.6)));
        Assert.NotEqual(Look(Scene(0.5)), Look(Scene(0.5), ox: 1));
        Assert.NotEqual(Look(Scene(0, 1, BuddyState.Thinking)), Look(Scene(0, 1.02, BuddyState.Thinking)));
        var confirm = new ConfirmView("c", "Press", 3, 0);
        Assert.NotEqual(
            Look(new Rendering.BuddyScene { Confirm = confirm, Time = 1 }),
            Look(new Rendering.BuddyScene { Confirm = confirm, Time = 1.1 }));
    }

    [Fact]
    public void Microphone_level_attacks_fast_and_releases_slowly()
    {
        var b = new BuddyModel(Pointer, 1, 0);
        b.SetMicLevel(1);
        b.Advance(Pointer, 1, 1);
        b.Advance(Pointer, 1.05, 1);
        Assert.True(b.MicLevel > 0.6);
        b.SetMicLevel(0);
        b.Advance(Pointer, 1.1, 1);
        Assert.True(b.MicLevel > 0.4);
        b.SetMicLevel(double.NaN);
        b.Advance(Pointer, 1.15, 1);
        Assert.True(double.IsFinite(b.MicLevel));
    }
}
