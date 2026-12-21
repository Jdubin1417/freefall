using Freefall.Overlay.Marks;

namespace Freefall.Overlay.Tests;

public sealed class DrawStoreTests
{
    static DrawItem Item(string? id = null, bool keep = false, double start = 0, double x = 0, bool system = false) =>
        new(new DrawSpec(DrawShape.Box) { Id = id, Keep = keep }, new DrawPlacement(new RectD(x, 0, 10, 10)), start, 1) { System = system };

    [Fact]
    public void At_most_24_on_screen_the_oldest_not_kept_goes_first()
    {
        var store = new DrawStore();
        var kept = Item("k", keep: true);
        Assert.True(store.TryAdd(kept, out _, out _));
        var first = Item();
        Assert.True(store.TryAdd(first, out _, out _));
        for (var i = 0; i < 22; i++)
        {
            Assert.True(store.TryAdd(Item(), out var none, out _));
            Assert.Empty(none);
        }
        Assert.Equal(24, store.Count);
        Assert.True(store.TryAdd(Item(), out var evicted, out _));
        Assert.Same(first, Assert.Single(evicted));
        Assert.Equal(24, store.Count);
        Assert.Contains(kept, store.Items);
    }

    [Fact]
    public void At_most_8_kept()
    {
        var store = new DrawStore();
        for (var i = 0; i < 8; i++)
        {
            Assert.True(store.TryAdd(Item("k" + i, keep: true), out _, out _));
        }
        Assert.False(store.TryAdd(Item("k9", keep: true), out _, out var error));
        Assert.StartsWith("draw_limit", error, StringComparison.Ordinal);
        Assert.True(store.TryAdd(Item("loose"), out _, out _));
        Assert.Equal(9, store.Count);
    }

    [Fact]
    public void Answers_count_as_kept_and_system_cards_count_for_nothing()
    {
        var answer = new DrawItem(new DrawSpec(DrawShape.Answer) { Text = "x" }, new DrawPlacement(default), 0, 1);
        Assert.True(answer.Kept);
        var store = new DrawStore { MaxOnScreen = 2, MaxKept = 1 };
        Assert.True(store.TryAdd(answer, out _, out _));
        Assert.True(store.TryAdd(Item(system: true, keep: true), out _, out _));
        Assert.True(store.TryAdd(Item(system: true, keep: true), out _, out _));
        Assert.Equal(1, store.Kept);
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void The_same_id_replaces()
    {
        var store = new DrawStore();
        var a = Item("save");
        store.TryAdd(a, out _, out _);
        var b = Item("save", x: 50);
        Assert.True(store.TryAdd(b, out var replaced, out _));
        Assert.Same(a, Assert.Single(replaced));
        Assert.Same(b, Assert.Single(store.Items));

        var full = new DrawStore { MaxKept = 1 };
        full.TryAdd(Item("k", keep: true), out _, out _);
        full.TryAdd(Item("x"), out _, out _);
        Assert.False(full.TryAdd(Item("x", keep: true), out _, out var error));
        Assert.StartsWith("draw_limit", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Erase_by_id_or_rect_dismiss_and_clear()
    {
        var store = new DrawStore();
        var a = Item("a", x: 0);
        var b = Item("b", x: 100);
        var c = Item(null, x: 200);
        var sys = Item(system: true, x: 0);
        foreach (var i in new[] { a, b, c, sys })
        {
            store.TryAdd(i, out _, out _);
        }
        Assert.Same(a, store.EraseName("a"));
        Assert.Null(store.EraseName("a"));
        Assert.Equal([b], store.EraseTouching(new RectD(105, 5, 2, 2)));
        Assert.Same(c, store.Dismiss(c.Key));
        Assert.Null(store.Dismiss("nope"));
        store.TryAdd(Item("d"), out _, out _);
        var v = store.Version;
        Assert.Single(store.Clear(includeSystem: false));
        Assert.Same(sys, Assert.Single(store.Items));
        Assert.True(store.Version > v);
        Assert.Single(store.Clear());
        Assert.Empty(store.Items);
    }

    [Fact]
    public void Ordinary_drawings_fade_after_six_seconds_kept_ones_stay()
    {
        var store = new DrawStore();
        var plain = Item(start: 10);
        var kept = Item("k", keep: true, start: 10);
        store.TryAdd(plain, out _, out _);
        store.TryAdd(kept, out _, out _);
        Assert.Equal(0, plain.Opacity(10));
        Assert.Equal(1, plain.Opacity(11));
        Assert.Equal(10 + 0.45 + DrawLimits.Life, plain.Until, 9);
        Assert.Equal(0.5, plain.Opacity(plain.Until + DrawItem.FadeOut / 2), 9);
        Assert.False(store.Expire(plain.Until + 0.5));
        Assert.True(store.Expire(plain.Until + DrawItem.FadeOut + 0.01));
        Assert.Same(kept, Assert.Single(store.Items));
        Assert.Equal(1, kept.Opacity(1e6));
        Assert.True(plain.Animating(plain.Until + 0.1));
        Assert.False(kept.Animating(100));
    }

    [Fact]
    public void Progress_eases_shapes_and_paces_ink()
    {
        var box = Item(start: 0);
        Assert.Equal(0, box.Progress(0));
        Assert.Equal(1 - Math.Pow(0.5, 3), box.Progress(0.225), 9);
        Assert.Equal(1, box.Progress(5));
        var pen = new DrawItem(new DrawSpec(DrawShape.Pen), new DrawPlacement(default), 0, 1, drawTime: 2);
        Assert.Equal(0.5, pen.Progress(1), 9);
        Assert.Equal(1, new DrawItem(new DrawSpec(DrawShape.Box), new DrawPlacement(default), 0, 1, drawTime: 0).Progress(0));
    }
}
