using System.Text.Json;
using Freefall.Core.Interop;
using Freefall.Core.Protocol;
using Freefall.Overlay.Companion;

namespace Freefall.Overlay.Marks;

/// <summary>What the mark pipeline needs from the overlay: the clock, the pointer, the displays,
/// the password-field lookup, and the acknowledgement back to the session.</summary>
internal interface IMarkHost
{
    double Now { get; }

    PointD Pointer { get; }

    IReadOnlyList<DisplayInfo> Displays { get; }

    bool DrawingPaused { get; }

    /// <summary>Look for password fields around (<paramref name="x"/>, <paramref name="y"/>) (global pixels)
    /// off the UI thread, and call <paramref name="done"/> back on the UI thread.</summary>
    void FindPasswordFields(int x, int y, Action<PasswordFields> done);

    void MarkDone(string cmdId, bool ok, string? error);

    void Log(string line);

    /// <summary>The drawings changed: redraw.</summary>
    void Changed();
}

/// <summary>
/// Shows (or refuses) the draw and point lines the session hands the overlay, and acknowledges
/// each one exactly once: <c>bad_command</c>, <c>no_frame_mapping</c>, <c>stale_target</c>,
/// <c>draw_paused</c>, <c>draw_secure_field</c> or <c>draw_limit</c> when refused.
/// </summary>
internal sealed class MarkPipeline(DrawStore store, BuddyModel buddy, IMarkHost host)
{
    public const string SecureRefusal = "draw_secure_field: never drawn over a password field";
    public const string PausedRefusal = "draw_paused: the user turned drawing off";
    public const int PasswordWaitMs = 300;

    readonly Dictionary<long, string> _pending = [];
    long _next;

    /// <summary>Requests waiting for the password-field lookup.</summary>
    public int Pending => _pending.Count;

    public void Handle(MarkRequest m)
    {
        var token = ++_next;
        _pending[token] = m.CmdId;
        Guard(token, () => Run(m, token));
    }

    /// <summary>Runs one step of a request; whatever goes wrong, the request is still answered (once).</summary>
    void Guard(long token, Action step)
    {
        try
        {
            step();
        }
#pragma warning disable CA1031 // The session waits for an answer to every mark: never leave one unanswered.
        catch (Exception e)
#pragma warning restore CA1031
        {
            host.Log($"mark failed: {e}");
            Finish(token, false, "bad_command: " + e.Message);
        }
    }

    /// <summary>The overlay is closing: whatever still waits is answered (not shown).</summary>
    public void CompleteAll()
    {
        foreach (var token in _pending.Keys.ToList())
        {
            Finish(token, false, "draw_paused: the overlay closed");
        }
    }

    void Finish(long token, bool ok, string? error = null)
    {
        if (_pending.Remove(token, out var cmdId))
        {
            host.MarkDone(cmdId, ok, error);
        }
    }

    void Run(MarkRequest m, long token)
    {
        FrameMapping? map = m.Mapping is { IsValid: true } mm ? mm : null;
        var parsed = DrawParser.Parse(m.Line, map?.FrameWidth, map?.FrameHeight);
        switch (parsed.Line)
        {
            case null:
                Finish(token, false, "bad_command: " + parsed.Error);
                return;
            case ClearLine:
                store.Clear(includeSystem: false);
                buddy.ClearInk();
                host.Changed();
                Finish(token, true);
                return;
            case PointLine p:
                RunPoint(p, m, map, token);
                return;
            case DrawLine d:
                RunDraw(d.Spec, m, map, token);
                return;
        }
    }

    void RunPoint(PointLine line, MarkRequest m, FrameMapping? map, long token)
    {
        if (map is not { } mapping)
        {
            Finish(token, false, "no_frame_mapping");
            return;
        }
        RectD? el = null;
        PointD p;
        if (line.Element is not null)
        {
            if (m.Element is not { } e)
            {
                Finish(token, false, "stale_target");
                return;
            }
            el = DrawGeometry.ElementRect(e, mapping);
            p = el.Value.Center;
        }
        else
        {
            var (gx, gy) = mapping.ToGlobal(line.X, line.Y);
            p = new PointD(gx, gy);
        }
        var display = DisplayInfo.For(p, host.Displays);
        var s = display.Scale;
        var outline = el is { W: > 2, H: > 2 } r ? r : (RectD?)null;
        if (host.DrawingPaused || (outline is null && line.Label.Length == 0))
        {
            // Nothing drawn (or drawing is off): the companion just flies there.
            buddy.Point(p, host.Now, s);
            Finish(token, true);
            return;
        }
        // Under the companion, which lands on the point, and clear of its capsule.
        var below = p.Y + 70 * s;
        if (outline is { } o)
        {
            below = Math.Max(below, o.Bottom + 8 * s);
        }
        var cover = (outline ?? new RectD(p.X - 14 * s, p.Y - 14 * s, 28 * s, 28 * s)).Inflate(4 * s, 4 * s)
            .Union(new RectD(p.X - 14 * s, below, 28 * s, 24 * s));
        CheckFields(cover, token, () =>
        {
            var now = host.Now;
            buddy.Point(p, now, s);
            if (outline is { } box)
            {
                Add(new DrawItem(new DrawSpec(DrawShape.Box), new DrawPlacement(box.Inflate(4 * s, 4 * s)), now, s) { Home = display.WorkArea }, out _);
            }
            if (line.Label.Length > 0)
            {
                var spec = new DrawSpec(DrawShape.Label) { Text = line.Label };
                Add(new DrawItem(spec, new DrawPlacement(new RectD(p.X, p.Y, 0, 0), null, new PointD(p.X, below)), now, s) { Home = display.WorkArea }, out _);
            }
            host.Changed();
            Finish(token, true);
        });
    }

    void RunDraw(DrawSpec spec, MarkRequest m, FrameMapping? map, long token)
    {
        if (spec.Shape == DrawShape.Erase)
        {
            if (spec.Id is { } name)
            {
                store.EraseName(name);
            }
            else if (DrawGeometry.Place(spec, map) is { } place)
            {
                var s = DisplayInfo.For(place.Rect.Center, host.Displays).Scale;
                store.EraseTouching(place.Rect, 2 * s);
            }
            else
            {
                Finish(token, false, "no_frame_mapping");
                return;
            }
            host.Changed();
            Finish(token, true);
            return;
        }
        if (host.DrawingPaused)
        {
            Finish(token, false, PausedRefusal);
            return;
        }
        RectD? el = null;
        if (spec.Element is not null)
        {
            if (map is not { } elementMap)
            {
                Finish(token, false, "no_frame_mapping");
                return;
            }
            if (m.Element is not { } e)
            {
                Finish(token, false, "stale_target");
                return;
            }
            el = DrawGeometry.ElementRect(e, elementMap);
        }
        var pointer = host.Pointer;
        var guess = pointer;
        if (el is { } er)
        {
            guess = er.Center;
        }
        else if (map is { } gm && spec.Nums.Count >= 2)
        {
            var (gx, gy) = gm.ToGlobal(spec.Nums[0], spec.Nums[1]);
            guess = new PointD(gx, gy);
        }
        var display = DisplayInfo.For(guess, host.Displays);
        var free = spec.Shape == DrawShape.Answer && spec.Nums.Count == 0 && el is null;
        var placed = DrawGeometry.Place(spec, map, el, display.Bounds, display.Scale);
        if (placed is null && free)
        {
            placed = new DrawPlacement(new RectD(pointer.X, pointer.Y, 0, 0), null, pointer);
        }
        if (placed is not { } placement)
        {
            Finish(token, false, "no_frame_mapping");
            return;
        }
        void Show()
        {
            var now = host.Now;
            var s = display.Scale;
            var drawTime = 0.45;
            var start = now;
            if (spec.Shape.Paced())
            {
                drawTime = Polyline.Duration(placement.Points, (spec.Speed ?? DrawLimits.DefaultSpeed(spec.Shape)) * s);
                if (spec.Shape.IsInk())
                {
                    start += buddy.Trace(placement.Points, drawTime, now, s);
                }
            }
            var item = new DrawItem(spec, placement, start, s, drawTime) { OnElement = el is not null, Home = display.WorkArea };
            if (!Add(item, out var error))
            {
                if (spec.Shape.IsInk())
                {
                    buddy.ClearInk();
                }
                Finish(token, false, error);
                return;
            }
            host.Changed();
            Finish(token, true);
        }
        if (free)
        {
            Show();
            return;
        }
        CheckFields(DrawGeometry.CoverRect(placement, spec.Shape, display.Scale), token, Show);
    }

    bool Add(DrawItem item, out string? error)
    {
        if (store.TryAdd(item, out _, out var why))
        {
            error = null;
            return true;
        }
        error = why ?? "draw_limit";
        return false;
    }

    /// <summary>Never draw over a password field: only the fields' frames are read, never their values.
    /// A lookup that timed out lets the drawing through; any other failure refuses it.</summary>
    void CheckFields(RectD cover, long token, Action show)
    {
        var c = cover.Center;
        host.FindPasswordFields((int)Math.Round(c.X), (int)Math.Round(c.Y), fields => Guard(token, () =>
        {
            if (!_pending.ContainsKey(token))
            {
                return;
            }
            if (fields.Error is { } error)
            {
                if (!IsTimeout(error))
                {
                    host.Log($"password field lookup failed ({error}): drawing refused");
                    Finish(token, false, SecureRefusal);
                    return;
                }
                host.Log($"password field lookup timed out ({error}): drawing anyway");
            }
            else if (fields.Rects.Any(r => r.Length >= 4 && new RectD(r[0], r[1], r[2], r[3]).Intersects(cover)))
            {
                Finish(token, false, SecureRefusal);
                return;
            }
            if (host.DrawingPaused)
            {
                Finish(token, false, PausedRefusal);
                return;
            }
            show();
        }));
    }

    static bool IsTimeout(string error) =>
        error.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("time out", StringComparison.OrdinalIgnoreCase);

    /// <summary>A v1 <c>ink.draw</c>: circle, rect, arrow, line, text or clear in the latest frame's pixels.</summary>
    public void HandleInk(InkDraw ink, FrameMapping? mapping)
    {
        if (ink.Shape == "clear")
        {
            store.Clear(includeSystem: false);
            buddy.ClearInk();
            host.Changed();
            return;
        }
        if (mapping is not { IsValid: true } m || host.DrawingPaused)
        {
            return;
        }
        double? Num(string name) =>
            ink.Params.ValueKind == JsonValueKind.Object && ink.Params.TryGetProperty(name, out var v) &&
            v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
        var x = Num("x") ?? 0;
        var y = Num("y") ?? 0;
        var w = Num("w") ?? (Num("r") is double r ? r * 2 : 40);
        var h = Num("h") ?? w;
        PointD G(double px, double py)
        {
            var (gx, gy) = m.ToGlobal(px, py);
            return new PointD(gx, gy);
        }
        var a = G(x, y);
        var b = G(x + w, y + h);
        var rect = RectD.FromEdges(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        var display = DisplayInfo.For(rect.Center, host.Displays);
        var s = display.Scale;
        string? text = ink.Params.ValueKind == JsonValueKind.Object && ink.Params.TryGetProperty("text", out var t) &&
                       t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        DrawSpec spec;
        DrawPlacement place;
        var style = InkStyle.Normal;
        switch (ink.Shape)
        {
            case "rect":
                spec = new DrawSpec(DrawShape.Box);
                place = new DrawPlacement(rect);
                style = InkStyle.Dashed;
                break;
            case "circle":
                spec = new DrawSpec(DrawShape.Ellipse);
                place = new DrawPlacement(rect);
                break;
            case "arrow" or "line":
                {
                    var end = Num("x2") is double x2 && Num("y2") is double y2 ? G(x2, y2) : b;
                    if (end.DistanceTo(a) < 1)
                    {
                        return;
                    }
                    spec = new DrawSpec(ink.Shape == "arrow" ? DrawShape.Arrow : DrawShape.Line) { Straight = true };
                    place = new DrawPlacement(RectD.Bounding([a, end]), [a, end], a);
                    break;
                }
            case "text":
                if (string.IsNullOrWhiteSpace(text))
                {
                    return;
                }
                spec = new DrawSpec(DrawShape.Text) { Text = BuddyModel.Prefix(text.Trim(), DrawLimits.MaxText) };
                place = new DrawPlacement(rect, null, rect.Center);
                break;
            default:
                return;
        }
        spec.Color = ink.Color;
        var now = host.Now;
        var ttl = Math.Max(0, (ink.TtlMs ?? 1200) / 1000.0);
        var item = new DrawItem(spec, place, now, s, drawTime: 0) { Style = style, Home = display.WorkArea };
        item.Until = now + Math.Max(0, ttl - DrawItem.FadeOut);
        store.TryAdd(item, out _, out _);
        host.Changed();
    }
}
