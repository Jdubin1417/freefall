using System.Globalization;
using Freefall.Core.Overlay;
using Freefall.Overlay.Marks;

namespace Freefall.Overlay.Companion;

/// <summary>What the Drop shows.</summary>
internal enum BuddyState
{
    Idle,
    Listening,
    Thinking,
    Working,
    Waiting,
    Paused,
    Error,
    Done,
}

internal static class BuddyStates
{
    /// <summary>One mapping from protocol labels, in one place.</summary>
    public static BuddyState FromLabel(string? label) => label switch
    {
        "Listening" => BuddyState.Listening,
        "Thinking" => BuddyState.Thinking,
        "Working" => BuddyState.Working,
        "Paused" => BuddyState.Paused,
        "Waiting for you" => BuddyState.Waiting,
        _ => BuddyState.Idle,
    };

    public static string Word(this BuddyState s) => s switch
    {
        BuddyState.Listening => "Listening",
        BuddyState.Thinking => "Thinking",
        BuddyState.Working => "Working",
        BuddyState.Waiting => "Waiting for you",
        BuddyState.Paused => "Paused",
        BuddyState.Error => "Error",
        BuddyState.Done => "Done",
        _ => "",
    };

    /// <summary>The orange canopy colours (amber for waiting and paused, red for error).</summary>
    public static bool UsesCanopy(this BuddyState s) => s is not (BuddyState.Waiting or BuddyState.Paused or BuddyState.Error);
}

/// <summary>A speech bubble: a <c>say</c> types on (22 ms a character, at most 0.9 s), holds, then fades;
/// a Live transcript shows at once.</summary>
internal sealed record SpeechBubble(string Text, bool IsSay, double Start)
{
    public const double Fade = 0.4;

    double Typed => Math.Min(0.9, 0.022 * Text.Length);

    double Hold => IsSay ? 3 + 0.04 * Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length : 6;

    /// <summary>Characters visible at <paramref name="time"/>.</summary>
    public int Visible(double time)
    {
        if (!IsSay)
        {
            return Text.Length;
        }
        var per = Math.Min(0.022, 0.9 / Math.Max(1, Text.Length));
        var n = (int)Math.Clamp(Math.Floor((time - Start) / per + 1e-6), 0, Text.Length);
        // Never split a surrogate pair.
        return n > 0 && n < Text.Length && char.IsHighSurrogate(Text[n - 1]) ? n + 1 : n;
    }

    public double Opacity(double time)
    {
        var fadeStart = Start + Typed + Hold;
        return time < fadeStart ? 1 : Math.Max(0, 1 - (time - fadeStart) / Fade);
    }

    public bool Expired(double time) => time > Start + Typed + Hold + Fade;
}

/// <summary>A pending confirmation: its countdown runs from when the session asked.</summary>
internal sealed record ConfirmView(string Id, string Summary, double Total, double Start)
{
    public double Remaining(double time) => Math.Max(0, Total - (time - Start));

    public int Seconds(double time) => (int)Math.Ceiling(Remaining(time) - 1e-9);
}

/// <summary>Where the Drop is and how it moves this frame.</summary>
internal sealed class BuddyPose
{
    public PointD Tip { get; set; }

    public double Tilt { get; set; }

    public double Scale { get; set; } = 1;

    /// <summary>0...1.</summary>
    public double Breath { get; set; }

    public IReadOnlyList<(PointD Point, double Size, double Alpha)> Trail { get; set; } = [];

    public double Shake { get; set; }

    public double Time { get; set; }
}

/// <summary>
/// The companion's state and motion (a port of the Mac app's <c>BuddyModel</c>): label, state,
/// speech bubble, confirmation, flight, following the pointer. Pure: the controller advances it at
/// 60 Hz with the pointer and the clock, and the renderer draws it. Global physical pixels.
/// </summary>
internal sealed class BuddyModel
{
    /// <summary>Error and done go back to idle after this many seconds.</summary>
    public const double ResetAfter = 4;
    public const int WorkingDetailLimit = 28;
    public const int ErrorLimit = 40;

    /// <summary>How long a Guide point holds the Drop where it landed (seconds).</summary>
    public const double GuideHold = 6;

    /// <summary>Where the Drop rests from the pointer (points), so it never covers what is clicked.</summary>
    public static readonly PointD RestOffset = new(24, 20);

    Flight? _flight;
    double? _holdUntil;
    bool _flightRipples = true;
    (IReadOnlyList<PointD> Points, double Start, double Duration)? _trace;
    PointD _velocity;
    double _lastAdvance;
    double _lastStateChange;
    double? _errorStart;
    double? _stateReset;
    double _rawLevel;

    public BuddyModel(PointD pointer, double scale = 1, double now = 0)
    {
        Pose.Tip = Rest(pointer, scale);
        _lastStateChange = now;
    }

    public BuddyState State { get; private set; } = BuddyState.Idle;

    /// <summary>The capsule's words ("" hides the capsule).</summary>
    public string LabelText { get; private set; } = "";

    /// <summary>The whole reason behind the capsule's short notice (a click shows it), or null.</summary>
    public string? NoticeFull { get; private set; }

    public BuddyPose Pose { get; } = new();

    public SpeechBubble? Bubble { get; private set; }

    public ConfirmView? Confirm { get; private set; }

    /// <summary>Smoothed microphone level, 0...1.</summary>
    public double MicLevel { get; private set; }

    public bool Visible { get; set; } = true;

    public bool FollowPointer { get; set; } = true;

    public double SpeedFactor { get; set; } = 1;

    /// <summary>Windows "Show animations" is off: no flights, shimmer or breathing.</summary>
    public bool ReduceMotion { get; set; }

    public double? BurstStart { get; private set; }

    public (PointD Point, double Time)? Ripple { get; private set; }

    /// <summary>The current flight is a safety-gate preview (no ripple; <see cref="CancelPreview"/> takes it back).</summary>
    public bool Previewing { get; private set; }

    public bool Flying => _flight is not null;

    /// <summary>Nothing to show: idle, with no question, words, flight, trace or pointing pending.
    /// The overlay hides a resting companion unless the user keeps it on screen when idle.</summary>
    public bool Resting(double now) =>
        State == BuddyState.Idle && Confirm is null && Bubble is null && _flight is null && _trace is null &&
        !(_holdUntil > now) && Ripple is null;

    /// <summary>Stand beside the pointer at once (no flight): while hidden, so it comes back there.</summary>
    public void Settle(PointD pointer, double scale)
    {
        Pose.Tip = Rest(pointer, scale);
        Pose.Trail = [];
        _velocity = default;
    }

    public static PointD Rest(PointD pointer, double scale) => new(pointer.X + RestOffset.X * scale, pointer.Y + RestOffset.Y * scale);

    // ------------------------------------------------------------ state

    /// <summary>A label from the brain. "Listening" shows as idle while the microphone is closed.</summary>
    public void SetLabel(string label, string? detail, bool microphoneOpen, double now)
    {
        var shown = !microphoneOpen && label == "Listening" ? "Idle" : label;
        var s = BuddyStates.FromLabel(shown);
        var text = s switch
        {
            BuddyState.Working => Prefix(string.IsNullOrWhiteSpace(detail) ? shown : detail.Trim(), WorkingDetailLimit),
            BuddyState.Idle => "",
            _ => shown,
        };
        Set(s, text, now);
    }

    public void Set(BuddyState s, string? text, double now, bool resets = false)
    {
        if (s != State)
        {
            _lastStateChange = now;
        }
        State = s;
        LabelText = text ?? s.Word();
        NoticeFull = null;
        _errorStart = s == BuddyState.Error ? now : null;
        if (s == BuddyState.Done)
        {
            BurstStart = now;
        }
        _stateReset = resets || s is BuddyState.Error or BuddyState.Done ? now + ResetAfter : null;
    }

    /// <summary>A few plain words on the capsule: 40 characters at most, never cut mid-word.</summary>
    public void ShowError(string text, double now) => Set(BuddyState.Error, Notice.Fit(text, ErrorLimit), now);

    /// <summary>A notice: its short line on the capsule, its full reason a click away.</summary>
    public void ShowNotice(Notice n, BuddyState state, double now)
    {
        Set(state, n.Short, now, resets: true);
        NoticeFull = n.Full != n.Short ? n.Full : null;
    }

    /// <summary>Everything stopped (Esc twice, Stop): amber, "Stopped", then idle.</summary>
    public void SetStopped(double now)
    {
        CancelFlight();
        Set(BuddyState.Paused, "Stopped", now, resets: true);
    }

    public void Say(string text, double now)
    {
        var t = text.Trim();
        Bubble = t.Length == 0 ? null : new SpeechBubble(t, true, now);
    }

    public void Transcript(string text, double now)
    {
        var t = text.Trim();
        Bubble = t.Length == 0 ? null : new SpeechBubble(t, false, now);
    }

    public void ClearBubble() => Bubble = null;

    /// <summary>The session asks: the pill counts down from when it asked (<paramref name="elapsed"/> seconds ago).</summary>
    public void RequestConfirm(string id, string summary, double seconds, double elapsed, double now)
    {
        Confirm = new ConfirmView(id, summary, Math.Max(1, seconds), now - Math.Max(0, elapsed));
        Set(BuddyState.Waiting, BuddyState.Waiting.Word(), now);
    }

    /// <summary>The confirmation was answered (by the user, the deadline or Esc). False when it was not this one.</summary>
    public bool CloseConfirm(string id, bool approved, double now)
    {
        if (Confirm?.Id != id)
        {
            return false;
        }
        Confirm = null;
        if (!approved)
        {
            CancelPreview(null, now, 1);
        }
        Set(approved ? BuddyState.Working : BuddyState.Idle, null, now);
        return true;
    }

    public void SetMicLevel(double level) => _rawLevel = Math.Clamp(double.IsFinite(level) ? level : 0, 0, 1);

    // ------------------------------------------------------------ motion

    /// <summary>Fly the tip to a global point. The real pointer never moves: only the overlay does.</summary>
    public void Fly(PointD target, double now, double scale)
    {
        _holdUntil = null;
        Previewing = false;
        _flightRipples = true;
        if (ReduceMotion)
        {
            Pose.Tip = target;
            _flight = null;
            return;
        }
        _flight = Flight.Plan(Pose.Tip, target, now, SpeedFactor, scale);
    }

    /// <summary>A point line: fly there and stay for <paramref name="hold"/> seconds.</summary>
    public void Point(PointD target, double now, double scale, double hold = GuideHold)
    {
        Fly(target, now, scale);
        _holdUntil = now + hold + (_flight?.Duration ?? 0);
    }

    /// <summary>The safety gate is deciding a line that acts at <paramref name="target"/>: fly there now, as feedback only.</summary>
    public void Preview(PointD target, double now, double scale)
    {
        Fly(target, now, scale);
        _flightRipples = false;
        Previewing = true;
    }

    /// <summary>The previewed line will not run: go back to the pointer (no ripple). Null pointer: just stop previewing.</summary>
    public void CancelPreview(PointD? pointer, double now, double scale)
    {
        if (!Previewing)
        {
            return;
        }
        Previewing = false;
        _holdUntil = null;
        Pose.Trail = [];
        Pose.Tilt = 0;
        Pose.Scale = 1;
        if (pointer is not { } p)
        {
            return;
        }
        var home = Rest(p, scale);
        if (ReduceMotion)
        {
            Pose.Tip = home;
            _flight = null;
        }
        else
        {
            _flight = Flight.Plan(Pose.Tip, home, now, SpeedFactor, scale);
        }
        _flightRipples = false;
    }

    /// <summary>Ink: fly to the start of <paramref name="points"/>, then move along them for
    /// <paramref name="duration"/> seconds. Returns when the ink starts (seconds from now).</summary>
    public double Trace(IReadOnlyList<PointD> points, double duration, double now, double scale)
    {
        if (points.Count == 0 || ReduceMotion)
        {
            return 0;
        }
        Fly(points[0], now, scale);
        var begin = (_flight?.EndTime ?? now) + 0.05;
        _trace = (points, begin, duration);
        _holdUntil = begin + duration + 1.5;
        return begin - now;
    }

    /// <summary>Drawings were cleared: stop tracing and holding.</summary>
    public void ClearInk()
    {
        _holdUntil = null;
        _trace = null;
    }

    void CancelFlight()
    {
        _flight = null;
        _trace = null;
        _holdUntil = null;
        Previewing = false;
        Pose.Trail = [];
        Pose.Tilt = 0;
        Pose.Scale = 1;
    }

    /// <summary>One frame: move, breathe, shake, and expire timed state.</summary>
    public void Advance(PointD pointer, double now, double scale)
    {
        var dt = _lastAdvance == 0 ? 1.0 / 60 : Math.Clamp(now - _lastAdvance, 0, 0.05);
        _lastAdvance = now;
        var p = Pose;
        p.Time = now;
        // Microphone level: 40 ms attack, 180 ms release.
        var tau = _rawLevel > MicLevel ? 0.04 : 0.18;
        MicLevel += (_rawLevel - MicLevel) * (1 - Math.Exp(-dt / tau));

        if (_trace is { } tr && now >= tr.Start && (_flight?.Finished(now) ?? true))
        {
            _flight = null;
            var done = now >= tr.Start + tr.Duration;
            p.Tip = (done ? tr.Points[^1] : Polyline.PointAt(tr.Points, (now - tr.Start) / Math.Max(tr.Duration, 0.01))) ?? p.Tip;
            p.Trail = [];
            p.Tilt = 0;
            p.Scale = 1;
            if (done)
            {
                _trace = null;
            }
        }
        else if (_flight is { } f)
        {
            var (point, tilt, size) = f.Pose(now);
            p.Tip = point;
            p.Tilt = tilt;
            p.Scale = size;
            p.Trail = f.Trail(now);
            if (f.Finished(now))
            {
                _flight = null;
                p.Trail = [];
                p.Tilt = 0;
                p.Scale = 1;
                _velocity = default;
                if (_flightRipples)
                {
                    Ripple = (f.End, now);
                }
            }
        }
        else if (FollowPointer && State is not (BuddyState.Working or BuddyState.Waiting) && !(_holdUntil > now))
        {
            // A critically damped-ish spring toward the pointer's rest offset.
            var target = Rest(pointer, scale);
            const double k = 120;
            var damp = 2 * Math.Sqrt(k) * 0.72;
            var ax = k * (target.X - p.Tip.X) - damp * _velocity.X;
            var ay = k * (target.Y - p.Tip.Y) - damp * _velocity.Y;
            _velocity = new PointD(_velocity.X + ax * dt, _velocity.Y + ay * dt);
            p.Tip = new PointD(p.Tip.X + _velocity.X * dt, p.Tip.Y + _velocity.Y * dt);
            p.Trail = [];
        }

        // Idle breathing, 2 s after the last state change.
        p.Breath = !ReduceMotion && _flight is null && now - _lastStateChange > 2
            ? (1 - Math.Cos(2 * Math.PI * (now - _lastStateChange - 2) / 3.6)) / 2
            : 0;
        // Error shake: 3 cycles, 6 pt, 0.4 s.
        p.Shake = _errorStart is double e && now - e < 0.4 && !ReduceMotion
            ? 6 * scale * Math.Sin((now - e) / 0.4 * 3 * 2 * Math.PI) * (1 - (now - e) / 0.4)
            : 0;
        if (_stateReset is double r && now > r)
        {
            _stateReset = null;
            Set(BuddyState.Idle, "", now);
        }
        if (Bubble is { } b && b.Expired(now))
        {
            Bubble = null;
        }
        if (Confirm is { } c && c.Remaining(now) <= 0)
        {
            // The session answers no at its deadline; the pill just closes.
            Confirm = null;
            Set(BuddyState.Idle, "", now);
        }
        if (_holdUntil is double h && now >= h)
        {
            _holdUntil = null;
            _velocity = default;
        }
        if (Ripple is { } rp && now - rp.Time > 0.6)
        {
            Ripple = null;
        }
        if (BurstStart is double bs && now - bs > 0.7)
        {
            BurstStart = null;
        }
    }

    /// <summary>The first <paramref name="limit"/> characters (never splitting one).</summary>
    public static string Prefix(string s, int limit)
    {
        var info = new StringInfo(s);
        return info.LengthInTextElements <= limit ? s : info.SubstringByTextElements(0, limit);
    }
}
