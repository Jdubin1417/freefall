namespace Freefall.Overlay.Marks;

/// <summary>How a drawing is stroked: the model's shapes, or the v1 <c>ink.draw</c> inspect rectangle.</summary>
internal enum InkStyle
{
    Normal,
    Dashed,
}

/// <summary>One drawing on screen. Times are seconds on the overlay clock.</summary>
internal sealed class DrawItem
{
    public const double FadeIn = 0.15;
    public const double FadeOut = 0.8;

    public DrawItem(DrawSpec spec, DrawPlacement place, double start, double scale, double drawTime = 0.45, double life = DrawLimits.Life)
    {
        Spec = spec;
        Place = place;
        Start = start;
        Scale = scale;
        DrawTime = drawTime;
        Until = spec.Keep || spec.Shape == DrawShape.Answer ? double.PositiveInfinity : start + drawTime + life;
    }

    /// <summary>Unique on the board (the @id is the model's name for it, and may repeat over time).</summary>
    public string Key { get; } = Guid.NewGuid().ToString("N");

    public DrawSpec Spec { get; }

    public DrawPlacement Place { get; set; }

    public double Start { get; }

    /// <summary>When it starts fading; infinity when kept.</summary>
    public double Until { get; set; }

    /// <summary>Draw-on time (ink: its pace; shapes: a short stroke-in).</summary>
    public double DrawTime { get; }

    /// <summary>DPI scale of the display it was placed on (lengths in points times this).</summary>
    public double Scale { get; }

    /// <summary>The display a card or answer sits on (its work area), set when it is placed.</summary>
    public RectD? Home { get; set; }

    /// <summary>Drawn on an element (<c>#N</c>): a card's connector points at the element's rect.</summary>
    public bool OnElement { get; init; }

    /// <summary>Freefall's own card (a notice): outside the model's limits and never reported to the brain.</summary>
    public bool System { get; init; }

    public InkStyle Style { get; init; }

    /// <summary>Copy was pressed on this card (it says "Copied" for a moment).</summary>
    public double? CopiedAt { get; set; }

    /// <summary>How far a long answer is scrolled (pixels).</summary>
    public double Scroll { get; set; }

    public string? Name => Spec.Id;

    public bool Kept => double.IsPositiveInfinity(Until);

    public bool IsCard => Spec.Shape.IsCard();

    /// <summary>0...1: fades in, holds, fades out over its last 0.8 s.</summary>
    public double Opacity(double t)
    {
        var inK = Math.Clamp((t - Start) / FadeIn, 0, 1);
        var outK = Kept ? 1 : Math.Clamp((Until + FadeOut - t) / FadeOut, 0, 1);
        return inK * outK;
    }

    /// <summary>0...1 of the stroke drawn so far: ink and strokes at their pace, shapes with an ease-out.</summary>
    public double Progress(double t)
    {
        if (DrawTime <= 0)
        {
            return 1;
        }
        var u = Math.Clamp((t - Start) / DrawTime, 0, 1);
        return Spec.Shape.IsInk() || Spec.Shape == DrawShape.Stroke ? u : 1 - Math.Pow(1 - u, 3);
    }

    public bool Gone(double t) => t > Until + FadeOut;

    /// <summary>Still changing on screen at <paramref name="t"/> (drawing in, fading in or out).</summary>
    public bool Animating(double t) =>
        t < Start + Math.Max(DrawTime, FadeIn) + 0.05 || (!Kept && t >= Until - 0.05 && t <= Until + FadeOut + 0.05) ||
        (CopiedAt is double c && t - c < 1.6);
}

/// <summary>Every drawing on screen, with the client's limits: at most 24 on screen (the oldest one not
/// kept goes first) and 8 kept (<c>draw_limit</c>). A drawing with the same @id replaces the old one.</summary>
internal sealed class DrawStore
{
    readonly List<DrawItem> _items = [];

    public int MaxOnScreen { get; init; } = DrawLimits.MaxOnScreen;

    public int MaxKept { get; init; } = DrawLimits.MaxKept;

    public IReadOnlyList<DrawItem> Items => _items;

    /// <summary>Bumped on every change (renderers redraw when it moves).</summary>
    public int Version { get; private set; }

    public int Kept => _items.Count(i => i.Kept && !i.System);

    public int Count => _items.Count(i => !i.System);

    /// <summary>Add (or replace the drawing with the same @id). False with a <c>draw_limit</c> reason.
    /// <paramref name="evicted"/>: drawings it pushed out (the oldest ones not kept).</summary>
    public bool TryAdd(DrawItem item, out IReadOnlyList<DrawItem> evicted, out string? error)
    {
        evicted = [];
        error = null;
        if (item.System)
        {
            _items.Add(item);
            Version++;
            return true;
        }
        if (item.Name is { } name && _items.FindIndex(i => !i.System && i.Name == name) is var at and >= 0)
        {
            var old = _items[at];
            if (item.Kept && !old.Kept && Kept >= MaxKept)
            {
                error = $"draw_limit: at most {MaxKept} kept drawings";
                return false;
            }
            _items[at] = item;
            evicted = [old];
            Version++;
            return true;
        }
        if (item.Kept && Kept >= MaxKept)
        {
            error = $"draw_limit: at most {MaxKept} kept drawings; erase some first";
            return false;
        }
        var gone = new List<DrawItem>();
        while (Count >= MaxOnScreen)
        {
            var i = _items.FindIndex(x => !x.Kept && !x.System);
            if (i < 0)
            {
                // Nothing pushed out yet: put back what was taken (none), refuse.
                error = $"draw_limit: {MaxOnScreen} drawings on screen; clear first";
                _items.AddRange(gone);
                return false;
            }
            gone.Add(_items[i]);
            _items.RemoveAt(i);
        }
        _items.Add(item);
        evicted = gone;
        Version++;
        return true;
    }

    /// <summary><c>erase @id</c>.</summary>
    public DrawItem? EraseName(string name)
    {
        var i = _items.FindIndex(x => !x.System && x.Name == name);
        if (i < 0)
        {
            return null;
        }
        var it = _items[i];
        _items.RemoveAt(i);
        Version++;
        return it;
    }

    /// <summary>The eraser: every drawing whose bounds touch <paramref name="rect"/> goes.</summary>
    public IReadOnlyList<DrawItem> EraseTouching(RectD rect, double slack = 2)
    {
        var hit = _items.Where(i => !i.System && (i.Place.Rect.Inflate(slack, slack).Intersects(rect) || rect.Contains(i.Place.Anchor))).ToList();
        if (hit.Count > 0)
        {
            _items.RemoveAll(hit.Contains);
            Version++;
        }
        return hit;
    }

    public DrawItem? Dismiss(string key)
    {
        var i = _items.FindIndex(x => x.Key == key);
        if (i < 0)
        {
            return null;
        }
        var it = _items[i];
        _items.RemoveAt(i);
        Version++;
        return it;
    }

    /// <summary>Everything goes (with <paramref name="includeSystem"/> false, Freefall's own cards stay). Returns what went.</summary>
    public IReadOnlyList<DrawItem> Clear(bool includeSystem = true)
    {
        var gone = _items.Where(i => includeSystem || !i.System).ToList();
        if (gone.Count > 0)
        {
            _items.RemoveAll(gone.Contains);
            Version++;
        }
        return gone;
    }

    /// <summary>Drop drawings that have faded out. True when any went.</summary>
    public bool Expire(double t)
    {
        if (_items.RemoveAll(i => i.Gone(t)) == 0)
        {
            return false;
        }
        Version++;
        return true;
    }

    public DrawItem? Find(string key) => _items.Find(i => i.Key == key);

    /// <summary>Something about an item changed in place (Copied, scrolled): redraw.</summary>
    public void Touch() => Version++;
}
