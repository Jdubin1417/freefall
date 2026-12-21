using System.Diagnostics;
using Freefall.Core.Interop;
using Freefall.Core.Overlay;
using Freefall.Core.Protocol;
using Freefall.Core.Session;
using Freefall.Core.Settings;
using Freefall.Overlay.Companion;
using Freefall.Overlay.Marks;
using Freefall.Overlay.Rendering;
using Freefall.Overlay.Win32;

namespace Freefall.Overlay;

/// <summary>
/// The companion overlay and the drawings: click-through, topmost, never-activating layered windows
/// drawn with GDI+ and kept out of screen capture. Construct, start and use it on the app's UI thread
/// (its message loop dispatches the overlay's window messages and its 60 Hz timer); every
/// <see cref="SessionController"/> event arrives on that thread too.
/// </summary>
public sealed class OverlayController : IDisposable
{
    const uint TickMs = 15;

    readonly SessionController _session;
    readonly SettingsStore _settings;
    readonly INativeClient _native;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly DrawStore _store = new();
    readonly RenderKit _kit = new();
    readonly DrawRenderer _drawRenderer;
    readonly Dictionary<nint, DrawLayer> _layers = [];
    readonly Dictionary<(string Key, nint Display), RectD> _bounds = [];
    int _boundsVersion = -1;
    IReadOnlyList<DisplayInfo>? _boundsDisplays;

    AppSettings _current;
    BuddyModel? _buddy;
    MarkPipeline? _marks;
    MessageWindow? _messages;
    LayeredWindow? _buddyWindow;
    Surface? _buddySurface;
    List<BuddyHit> _buddyHits = [];
    BuddyLook? _lastLook;
    PointD _buddyOrigin;
    IReadOnlyList<DisplayInfo> _displays = [];
    int _uiThread;
    bool _started;
    bool _disposed;
    bool _drawingPaused;
    bool _micListening;
    bool _talking;
    double _lastEnvironment;
    double _lastTopmost;
    string? _buddyHover;
    string? _buddyPressed;
    string? _drawHover;
    (string Key, DrawHitKind Kind)? _drawHoverButton;
    (string Key, DrawHitKind Kind)? _drawPressed;

    // Fed from the audio thread.
    volatile bool _micFlag;
    long _micLevelBits;

    public OverlayController(SessionController session, SettingsStore settings, INativeClient native)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(native);
        _session = session;
        _settings = settings;
        _native = native;
        _current = settings.Current;
        _drawRenderer = new DrawRenderer(_kit);
    }

    double Now => 1 + _clock.Elapsed.TotalSeconds;

    /// <summary>Create the windows, subscribe to the session and settings, and start the 60 Hz timer.</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
        {
            return;
        }
        _started = true;
        _uiThread = Environment.CurrentManagedThreadId;
        var now = Now;
        RefreshEnvironment(now);
        var pointer = Displays.Pointer();
        _buddy = new BuddyModel(pointer, ScaleAt(pointer), now) { ReduceMotion = SystemPrefs.AnimationsOff() };
        _marks = new MarkPipeline(_store, _buddy, new MarkHost(this));
        _messages = new MessageWindow();
        _messages.Tick += Tick;
        _buddyWindow = new LayeredWindow { WantsHand = () => _buddyHover is not null };
        _buddyWindow.Button += OnBuddyButton;
        _buddyWindow.EnvironmentChanged += OnEnvironmentChanged;

        _session.Overlay += OnSessionEvent;
        _session.MarkRequested += OnMarkRequested;
        _session.ConfirmRequested += OnConfirmRequested;
        _session.ConfirmClosed += OnConfirmClosed;
        _session.NoticeRaised += OnNotice;
        _session.StateChanged += OnSessionState;
        _settings.Changed += OnSettingsChanged;

        ApplySettings(_settings.Current);
        if (_session.Confirm is { } pending)
        {
            OnConfirmRequested(pending);
        }
        _messages.StartTimer(TickMs);
    }

    /// <summary>Show or hide the companion, follow the pointer, flight speed, drawing on or off, and what
    /// screen capture sees (SeeFreefall, DrawingsVisible, CaptureMode). Call it whenever settings change
    /// (it is also called by <see cref="Start"/> and on <see cref="SettingsStore.Changed"/>).</summary>
    public void ApplySettings(AppSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        _current = s;
        if (_buddy is null || _disposed)
        {
            return;
        }
        _buddy.Visible = s.ShowBuddy;
        _buddy.FollowPointer = s.FollowCursor;
        _buddy.SpeedFactor = Flight.SpeedFactor(s.CursorSpeed);
        if (!s.DrawingOn && _store.Count > 0)
        {
            ClearDrawings(byUser: false);
        }
        _buddyWindow?.SetCaptureExcluded(!s.SeeFreefall);
        foreach (var layer in _layers.Values)
        {
            layer.Window.SetCaptureExcluded(!DrawingsInCapture);
        }
    }

    /// <summary>The drawing layer is in the frames the model sees (draw.visible): full-screen capture
    /// with Drawings visible on, or Freefall visible to capture altogether.</summary>
    bool DrawingsInCapture =>
        _current.SeeFreefall || (_current.DrawingOn && _current.DrawingsVisible && _current.CaptureMode == "screen");

    /// <summary>The user turned drawing off (or back on): new draw lines are refused with draw_paused
    /// and what is on screen goes. The brain hears draw.event paused or resumed.</summary>
    public bool DrawingPaused
    {
        get => _drawingPaused;
        set
        {
            if (value == _drawingPaused)
            {
                return;
            }
            _drawingPaused = value;
            if (value)
            {
                ClearDrawings(byUser: false);
            }
            _session.SendDrawEvent(value ? "paused" : "resumed", null, "user");
        }
    }

    /// <summary>Clear every drawing. <paramref name="byUser"/>: the user did it (Esc, a menu), so the
    /// brain hears draw.event cleared.</summary>
    public void ClearDrawings(bool byUser)
    {
        var gone = _store.Clear();
        _buddy?.ClearInk();
        var model = gone.Where(i => !i.System).ToList();
        if (byUser && model.Count > 0)
        {
            _session.SendDrawEvent("cleared", [.. model.Select(i => i.Name).OfType<string>().Distinct()], "user");
        }
    }

    /// <summary>The microphone's level for the listening rings (any thread). <paramref name="listening"/>:
    /// the microphone is capturing now.</summary>
    public void SetMicLevel(bool listening, float level)
    {
        _micFlag = listening;
        Interlocked.Exchange(ref _micLevelBits, BitConverter.DoubleToInt64Bits(float.IsFinite(level) ? level : 0));
    }

    /// <summary>The overlay's windows (the companion and the drawing layers that exist now).</summary>
    public IReadOnlyList<nint> WindowHandles
    {
        get
        {
            var list = new List<nint>();
            if (_buddyWindow is { Handle: not 0 } b)
            {
                list.Add(b.Handle);
            }
            list.AddRange(_layers.Values.Select(l => l.Window.Handle).Where(h => h != 0));
            return list;
        }
    }

    bool MicOpen => _micListening || _session.Talking || _session.LiveOn;

    double ScaleAt(PointD p) => DisplayInfo.For(p, _displays).Scale;

    // ------------------------------------------------------------ session events (UI thread)

    void OnSessionEvent(SessionEvent e)
    {
        if (_buddy is not { } b)
        {
            return;
        }
        var now = Now;
        switch (e)
        {
            case LabelUpdated l:
                b.SetLabel(l.Label, l.Detail, MicOpen, now);
                break;
            case CommandActing { Point: [var x, var y] }:
                {
                    var target = new PointD(x, y);
                    b.Fly(target, now, ScaleAt(target));
                    break;
                }
            case SafetyUpdate s:
                OnSafety(b, s, now);
                break;
            case TaskUpdated { State: "done" } when b.State != BuddyState.Error:
                b.Set(BuddyState.Done, null, now);
                break;
            case Say say:
                b.Say(say.Text, now);
                break;
            case LiveState live:
                // A Live error was already raised as a notice: never paint over it.
                if (live.On)
                {
                    b.Set(BuddyState.Listening, null, now);
                }
                else if (b.State == BuddyState.Listening && !_micListening && !_session.Talking)
                {
                    b.Set(BuddyState.Idle, "", now);
                }
                break;
            case LiveTranscript tr:
                if (tr.Role == "user")
                {
                    b.Transcript(tr.Text, now);
                }
                else
                {
                    b.Say(tr.Text, now);
                }
                break;
            case LiveActivity { Who: "user", Active: true } when _session.CurrentTask is not { Running: true }:
                b.Set(BuddyState.Listening, null, now);
                break;
            case InputNacked n:
                b.CancelPreview(Displays.Pointer(), now, ScaleAt(b.Pose.Tip));
                if (n.Scope == "escape")
                {
                    ClearDrawings(byUser: false);
                    b.SetStopped(now);
                }
                break;
            case EscapePressed:
                if (b.Confirm is { } c)
                {
                    _session.Deny(c.Id);
                }
                ClearDrawings(byUser: true);
                break;
            case InkDraw ink:
                _marks?.HandleInk(ink, _session.LastFrame?.Mapping);
                break;
            case HostEnded ended:
                ClearDrawings(byUser: false);
                b.CancelPreview(Displays.Pointer(), now, ScaleAt(b.Pose.Tip));
                if (b.Confirm is { } open)
                {
                    b.CloseConfirm(open.Id, false, now);
                }
                if (ended.StoppedByUser)
                {
                    b.SetStopped(now);
                }
                break;
            // BrainError: SessionController raises its notice first (OnNotice shows it, with the full reason a click away).
        }
    }

    void OnSafety(BuddyModel b, SafetyUpdate s, double now)
    {
        if (!s.Finished && s.Target is [var tx, var ty] && !s.Withdrawn && _session.LastFrame is { Mapping.IsValid: true } frame)
        {
            var (gx, gy) = frame.Mapping.ToGlobal(tx, ty);
            var p = new PointD(gx, gy);
            b.Preview(p, now, ScaleAt(p));
        }
        if (s.Outcome == "block" || s.Withdrawn)
        {
            b.CancelPreview(Displays.Pointer(), now, ScaleAt(b.Pose.Tip));
        }
        if (s.Outcome == "block")
        {
            b.ShowError(string.IsNullOrWhiteSpace(s.Reason) ? "Blocked for safety" : s.Reason, now);
        }
    }

    void OnMarkRequested(MarkRequest m)
    {
        if (_marks is null)
        {
            _session.MarkDone(m.CmdId, true, null);
            return;
        }
        _marks.Handle(m);
    }

    void OnConfirmRequested(PendingConfirm pc)
    {
        var elapsed = (DateTimeOffset.Now - pc.Asked).TotalSeconds;
        _buddy?.RequestConfirm(pc.Id, pc.Summary, pc.Seconds, elapsed, Now);
    }

    void OnConfirmClosed(ConfirmAnswered answered) => _buddy?.CloseConfirm(answered.ConfirmId, answered.Approved, Now);

    void OnNotice(Notice n)
    {
        var state = n == Notice.Reconnected ? BuddyState.Done
            : n == Notice.StoppedByUser ? BuddyState.Paused
            : BuddyState.Error;
        _buddy?.ShowNotice(n, state, Now);
    }

    void OnSessionState()
    {
        if (_buddy is not { } b || _session.Talking == _talking)
        {
            return;
        }
        _talking = _session.Talking;
        if (_talking && b.State is BuddyState.Idle or BuddyState.Done or BuddyState.Error)
        {
            b.Set(BuddyState.Listening, null, Now);
        }
        else if (!_talking && b.State == BuddyState.Listening && !_session.LiveOn && !_micListening)
        {
            b.Set(BuddyState.Idle, "", Now);
        }
    }

    void OnSettingsChanged(AppSettings s)
    {
        if (Environment.CurrentManagedThreadId == _uiThread)
        {
            ApplySettings(s);
        }
        else
        {
            _messages?.Post(() => ApplySettings(s));
        }
    }

    void OnEnvironmentChanged() => RefreshEnvironment(Now);

    void RefreshEnvironment(double now)
    {
        _lastEnvironment = now;
        _displays = Displays.All();
        var theme = SystemPrefs.DarkMode() ? Theme.Dark : Theme.Light;
        if (theme != _kit.Theme)
        {
            _kit.Theme = theme;
            _store.Touch();
        }
        if (_buddy is { } b)
        {
            b.ReduceMotion = SystemPrefs.AnimationsOff();
        }
    }

    // ------------------------------------------------------------ the frame (WM_TIMER, ~60 Hz)

    void Tick()
    {
        if (_disposed || _buddy is not { } b)
        {
            return;
        }
        var now = Now;
        if (now - _lastEnvironment > 3)
        {
            RefreshEnvironment(now);
        }
        var pointer = Displays.Pointer();
        ApplyMicrophone(b, now);
        b.Advance(pointer, now, ScaleAt(pointer));
        _store.Expire(now);
        UpdateBuddy(b, now, pointer);
        UpdateDrawings(now, pointer);
        if (now - _lastTopmost > 1)
        {
            _lastTopmost = now;
            // Drawings first: the companion and its pills stay above them.
            foreach (var layer in _layers.Values)
            {
                layer.Window.KeepOnTop();
            }
            _buddyWindow?.KeepOnTop();
        }
    }

    void ApplyMicrophone(BuddyModel b, double now)
    {
        var listening = _micFlag;
        if (listening != _micListening)
        {
            _micListening = listening;
            if (listening && b.State is BuddyState.Idle or BuddyState.Done or BuddyState.Error)
            {
                b.Set(BuddyState.Listening, null, now);
            }
            else if (!listening && b.State == BuddyState.Listening && !_session.LiveOn && !_session.Talking)
            {
                b.Set(BuddyState.Idle, "", now);
            }
        }
        b.SetMicLevel(listening ? BitConverter.Int64BitsToDouble(Interlocked.Read(ref _micLevelBits)) : 0);
    }

    void UpdateBuddy(BuddyModel b, double now, PointD pointer)
    {
        if (_buddyWindow is not { } window)
        {
            return;
        }
        // Off screen when hidden, or resting (unless the user keeps it there when idle);
        // a question still shows its pill.
        var resting = b.Resting(now);
        if ((!b.Visible || (resting && !_current.CompanionWhenIdle)) && b.Confirm is null)
        {
            if (resting)
            {
                b.Settle(pointer, ScaleAt(pointer));
            }
            window.Hide();
            window.ClickThrough = true;
            _lastLook = null;
            _buddyHits = [];
            _buddyHover = null;
            return;
        }
        var tip = b.Pose.Tip;
        var display = DisplayInfo.For(tip, _displays);
        var s = display.Scale;
        var w = (int)Math.Ceiling(BuddyLayout.Width * s);
        var h = (int)Math.Ceiling(BuddyLayout.Height * s);
        if (_buddySurface is not { } surface || surface.Width != w || surface.Height != h)
        {
            _buddySurface?.Dispose();
            _buddySurface = surface = new Surface(w, h);
        }
        var tipLocal = BuddyLayout.TipLocal(s);
        var ox = (int)Math.Round(tip.X - tipLocal.X);
        var oy = (int)Math.Round(tip.Y - tipLocal.Y);
        _buddyOrigin = new PointD(ox, oy);
        var center = new PointD(tip.X + 13 * s, tip.Y + 13 * s);
        var scene = new BuddyScene
        {
            Scale = s,
            Tip = tip - _buddyOrigin,
            State = b.State,
            Time = now,
            Breath = b.Pose.Breath,
            Tilt = b.Pose.Tilt,
            PoseScale = b.Pose.Scale,
            Shake = b.Pose.Shake,
            MicLevel = b.MicLevel,
            ShowDrop = b.Visible,
            ReduceMotion = b.ReduceMotion,
            BurstAge = b.BurstStart is double burst ? now - burst : null,
            Trail = [.. b.Pose.Trail.Select(t => (t.Point - _buddyOrigin, t.Size, t.Alpha))],
            Ripple = b.Ripple is { } r ? (r.Point - _buddyOrigin, now - r.Time) : null,
            LabelText = b.LabelText,
            NoticeClickable = b.NoticeFull is not null,
            Confirm = b.Confirm,
            Bubble = b.Bubble,
            BubbleOnLeft = center.X + (24 + 240) * s > display.Bounds.Right,
            Fit = display.WorkArea.Offset(-ox, -oy),
            Hover = _buddyHover,
            Pressed = _buddyPressed,
        };
        // Repaint only when something visible changed (idle breathing is quantized to keep the CPU quiet).
        var look = BuddyLook.Of(scene, ox, oy, _kit.Theme.IsDark);
        if (look != _lastLook || !window.Shown)
        {
            _lastLook = look;
            using (var g = surface.Begin())
            {
                _buddyHits = BuddyRenderer.Render(g, scene, _kit);
            }
            window.Present(surface, ox, oy);
        }
        var hit = BuddyHitAt(pointer - _buddyOrigin);
        window.ClickThrough = hit is null;
        _buddyHover = hit is null or BuddyRenderer.Pill ? null : hit;
    }

    /// <summary>The most specific thing under a window point: a button before its pill.</summary>
    string? BuddyHitAt(PointD local)
    {
        for (var i = _buddyHits.Count - 1; i >= 0; i--)
        {
            if (_buddyHits[i].Rect.Contains(local))
            {
                return _buddyHits[i].Id;
            }
        }
        return null;
    }

    void OnBuddyButton(int x, int y, bool down)
    {
        if (_buddy is not { } b)
        {
            return;
        }
        var id = BuddyHitAt(new PointD(x, y));
        if (down)
        {
            _buddyPressed = id;
            return;
        }
        var pressed = _buddyPressed;
        _buddyPressed = null;
        if (id is null || id != pressed)
        {
            return;
        }
        switch (id)
        {
            case BuddyRenderer.Stop:
                _session.Stop();
                break;
            case BuddyRenderer.Cancel when b.Confirm is { } c:
                _session.Deny(c.Id);
                break;
            case BuddyRenderer.Now when b.Confirm is { } c:
                // The session ignores a yes in the pill's first half second; the pill never says yes itself.
                _session.Approve(c.Id);
                break;
            case BuddyRenderer.NoticeHit when b.NoticeFull is { } full:
                ShowNoticeCard(b, full);
                break;
        }
    }

    /// <summary>The whole reason behind the capsule's notice, in a card next to the companion.</summary>
    void ShowNoticeCard(BuddyModel b, string full)
    {
        foreach (var old in _store.Items.Where(i => i.System).ToList())
        {
            _store.Dismiss(old.Key);
        }
        var tip = b.Pose.Tip;
        var display = DisplayInfo.For(tip, _displays);
        var s = display.Scale;
        var near = new RectD(tip.X - 12 * s, tip.Y, 50 * s, 70 * s);
        var item = new DrawItem(new DrawSpec(DrawShape.Answer) { Text = full, Icon = "info.circle" }, new DrawPlacement(near), Now, s)
        {
            System = true,
            OnElement = true,
            Home = display.WorkArea,
        };
        _store.TryAdd(item, out _, out _);
    }

    // ------------------------------------------------------------ the drawing layers

    void UpdateDrawings(double now, PointD pointer)
    {
        var items = _store.Items;
        if (_boundsVersion != _store.Version || _boundsDisplays != _displays)
        {
            _bounds.Clear();
            _boundsVersion = _store.Version;
            _boundsDisplays = _displays;
        }
        var seen = new HashSet<nint>();
        foreach (var d in _displays)
        {
            var mine = new List<DrawItem>();
            RectD? area = null;
            foreach (var it in items)
            {
                if (it.IsCard && !_drawRenderer.Touches(it, d.Bounds))
                {
                    continue;
                }
                if (!_bounds.TryGetValue((it.Key, d.Handle), out var vb))
                {
                    vb = _drawRenderer.VisualBounds(it, d.Bounds);
                    _bounds[(it.Key, d.Handle)] = vb;
                }
                if (!vb.Intersects(d.Bounds))
                {
                    continue;
                }
                mine.Add(it);
                area = area is { } a ? a.Union(vb) : vb;
            }
            if (area?.Intersection(d.Bounds) is not { W: >= 1, H: >= 1 } clip)
            {
                continue;
            }
            seen.Add(d.Handle);
            if (!_layers.TryGetValue(d.Handle, out var layer))
            {
                layer = NewLayer(d);
                _layers[d.Handle] = layer;
            }
            layer.Items = mine;
            layer.Display = d;
            // The window covers only what is drawn (a full 4K bitmap at 60 Hz is far too slow).
            var x = (int)Math.Floor(clip.X);
            var y = (int)Math.Floor(clip.Y);
            var w = (int)Math.Ceiling(clip.Right) - x;
            var h = (int)Math.Ceiling(clip.Bottom) - y;
            if (layer.Surface is not { } surface || surface.Width < w || surface.Height < h || surface.Width > w + 512 || surface.Height > h + 512)
            {
                layer.Surface?.Dispose();
                layer.Surface = surface = new Surface((w + 63) / 64 * 64, (h + 63) / 64 * 64);
                layer.Version = -1;
            }
            var origin = new PointD(x, y);
            var animating = mine.Any(i => i.Animating(now));
            if (layer.Version == _store.Version && layer.Origin == origin && !animating && !layer.WasAnimating)
            {
                continue;
            }
            using (var g = surface.Begin())
            {
                layer.Hits = _drawRenderer.Render(g, new DrawScene
                {
                    Items = mine,
                    Time = now,
                    Bounds = d.Bounds,
                    Origin = origin,
                    Hover = _drawHover,
                    HoverButton = _drawHoverButton,
                });
            }
            var first = !layer.Window.Shown;
            layer.Window.Present(surface, x, y);
            if (first)
            {
                _buddyWindow?.KeepOnTop();
            }
            layer.Origin = origin;
            layer.Version = _store.Version;
            layer.WasAnimating = animating;
        }
        foreach (var gone in _layers.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _layers[gone].Dispose();
            _layers.Remove(gone);
        }

        // Hover and click-through: only what is drawn under the pointer takes clicks.
        DrawHit? hit = null;
        foreach (var layer in _layers.Values)
        {
            var over = layer.Display.Bounds.Contains(pointer)
                ? DrawRenderer.HitTest(pointer, layer.Items, layer.Hits, _drawHover, now)
                : null;
            layer.Window.ClickThrough = over is null;
            hit ??= over;
        }
        var hover = hit is { Kind: DrawHitKind.Shape or DrawHitKind.Close } ? hit.Value.Key : null;
        (string, DrawHitKind)? button = hit is { Kind: DrawHitKind.Copy or DrawHitKind.Insert or DrawHitKind.Dismiss } hb ? (hb.Key, hb.Kind) : null;
        if (hover != _drawHover || button != _drawHoverButton)
        {
            _drawHover = hover;
            _drawHoverButton = button;
            _store.Touch();
        }
    }

    DrawLayer NewLayer(DisplayInfo d)
    {
        var window = new LayeredWindow();
        var layer = new DrawLayer(window, d);
        window.WantsHand = () => _drawHover is not null || _drawHoverButton is not null;
        window.Button += (x, y, down) => OnDrawButton(layer, x, y, down);
        window.Wheel += OnDrawWheel;
        window.EnvironmentChanged += OnEnvironmentChanged;
        window.SetCaptureExcluded(!DrawingsInCapture);
        return layer;
    }

    void OnDrawButton(DrawLayer layer, int x, int y, bool down)
    {
        var now = Now;
        var p = new PointD(layer.Origin.X + x, layer.Origin.Y + y);
        var hit = DrawRenderer.HitTest(p, layer.Items, layer.Hits, _drawHover, now);
        if (down)
        {
            _drawPressed = hit is { } h ? (h.Key, h.Kind) : null;
            return;
        }
        var pressed = _drawPressed;
        _drawPressed = null;
        if (hit is not { } up || pressed != (up.Key, up.Kind) || _store.Find(up.Key) is not { } item)
        {
            return;
        }
        switch (up.Kind)
        {
            case DrawHitKind.Copy:
                if (ClipboardText.Set(_buddyWindow?.Handle ?? layer.Window.Handle, (item.Spec.Text ?? "").Trim()))
                {
                    item.CopiedAt = now;
                    _store.Touch();
                }
                break;
            case DrawHitKind.Insert:
                _session.InsertAnswer(item.Spec.Text ?? "");
                break;
            default:
                Dismiss(item);
                break;
        }
    }

    void OnDrawWheel(int delta, int x, int y)
    {
        var p = new PointD(x, y);
        foreach (var layer in _layers.Values.Where(l => l.Display.Bounds.Contains(p)))
        {
            if (DrawRenderer.HitTest(p, layer.Items, layer.Hits, _drawHover, Now) is { } hit &&
                _store.Find(hit.Key) is { Spec.Shape: DrawShape.Answer } item)
            {
                item.Scroll -= delta / 120.0 * 48 * item.Scale;
                _store.Touch();
            }
        }
    }

    /// <summary>The user dismissed one drawing (its close button, a click on it, a card's Dismiss).</summary>
    void Dismiss(DrawItem item)
    {
        if (_store.Dismiss(item.Key) is null || item.System)
        {
            return;
        }
        _session.SendDrawEvent("dismissed", item.Name is { } name ? [name] : null, "user");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_started)
        {
            _session.Overlay -= OnSessionEvent;
            _session.MarkRequested -= OnMarkRequested;
            _session.ConfirmRequested -= OnConfirmRequested;
            _session.ConfirmClosed -= OnConfirmClosed;
            _session.NoticeRaised -= OnNotice;
            _session.StateChanged -= OnSessionState;
            _settings.Changed -= OnSettingsChanged;
        }
        _marks?.CompleteAll();
        _messages?.Close();
        _buddyWindow?.Dispose();
        _buddySurface?.Dispose();
        foreach (var layer in _layers.Values)
        {
            layer.Dispose();
        }
        _layers.Clear();
        _kit.Dispose();
    }

    /// <summary>One display's drawing window and what it last drew.</summary>
    sealed class DrawLayer(LayeredWindow window, DisplayInfo display) : IDisposable
    {
        public LayeredWindow Window { get; } = window;

        public DisplayInfo Display { get; set; } = display;

        /// <summary>The window's top-left (global pixels).</summary>
        public PointD Origin { get; set; }

        public Surface? Surface { get; set; }

        public IReadOnlyList<DrawItem> Items { get; set; } = [];

        public List<DrawHit> Hits { get; set; } = [];

        public int Version { get; set; } = -1;

        public bool WasAnimating { get; set; }

        public void Dispose()
        {
            Window.Dispose();
            Surface?.Dispose();
        }
    }

    /// <summary>The mark pipeline's view of the overlay.</summary>
    sealed class MarkHost(OverlayController o) : IMarkHost
    {
        public double Now => o.Now;

        public PointD Pointer => Win32.Displays.Pointer();

        public IReadOnlyList<DisplayInfo> Displays => o._displays;

        public bool DrawingPaused => o._drawingPaused;

        public void FindPasswordFields(int x, int y, Action<PasswordFields> done)
        {
            var messages = o._messages;
            var native = o._native;
            _ = Task.Run(() =>
            {
                PasswordFields fields;
                try
                {
                    fields = native.PasswordRects(x, y, MarkPipeline.PasswordWaitMs);
                }
#pragma warning disable CA1031 // Any failure to read the fields refuses the drawing; it must never go unanswered.
                catch (Exception e)
#pragma warning restore CA1031
                {
                    fields = new PasswordFields([], "lookup failed: " + e.Message);
                }
                messages?.Post(() => done(fields));
            });
        }

        public void MarkDone(string cmdId, bool ok, string? error) => o._session.MarkDone(cmdId, ok, error);

        public void Log(string line) => Trace.WriteLine("freefall overlay: " + line);

        public void Changed()
        {
        }
    }
}
