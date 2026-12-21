using System.Drawing;
using Freefall.Overlay.Companion;

namespace Freefall.Overlay.Rendering;

/// <summary>Freefall's overlay colours (the Mac app's Theme tokens), light or dark like Windows apps.</summary>
internal sealed class Theme
{
    Theme(bool dark)
    {
        IsDark = dark;
        Hold = dark ? Hex(0xFFBB2E) : Hex(0xF2A600);
        HoldDeep = dark ? Hex(0xE8A010) : Hex(0xD48A00);
        Cutaway = dark ? Hex(0xFF5577) : Hex(0xE3365A);
        Landed = dark ? Hex(0x38C98B) : Hex(0x1FA971);
        Sky = dark ? Hex(0x7EAFFF) : Hex(0x5E9BFF);
        Ink = dark ? Hex(0xF3F4F7) : Hex(0x15171C);
        Ink2 = dark ? Hex(0xA4A9B5) : Hex(0x5A606C);
        Surface = dark ? Hex(0x23252D, 0.96) : Hex(0xFFFFFF, 0.96);
        SurfaceSunken = dark ? Hex(0x15171C) : Hex(0xF2F3F5);
        Hairline = dark ? Hex(0xFFFFFF, 0.10) : Hex(0x15171C, 0.10);
        HairlineStrong = dark ? Hex(0xFFFFFF, 0.16) : Hex(0x15171C, 0.16);
    }

    public static Theme Light { get; } = new(false);

    public static Theme Dark { get; } = new(true);

    public bool IsDark { get; }

    /// <summary>The Drop's warm orange (the brand accent) and its gradient ends.</summary>
    public Color Canopy { get; } = Hex(0xF26B3A);

    public Color CanopyHi { get; } = Hex(0xFF9466);

    public Color CanopyDeep { get; } = Hex(0xD9501F);

    public Color Hold { get; }

    public Color HoldDeep { get; }

    public Color Cutaway { get; }

    public Color Landed { get; }

    public Color Sky { get; }

    public Color Ink { get; }

    public Color Ink2 { get; }

    /// <summary>The glass of pills, bubbles and cards (GDI+ has no blur, so it is nearly opaque).</summary>
    public Color Surface { get; }

    public Color SurfaceSunken { get; }

    public Color Hairline { get; }

    public Color HairlineStrong { get; }

    public Color Dot(BuddyState s) => s switch
    {
        BuddyState.Waiting or BuddyState.Paused => Hold,
        BuddyState.Error => Cutaway,
        BuddyState.Done => Landed,
        _ => Canopy,
    };

    /// <summary>The Drop's body gradient, top-left to bottom-right.</summary>
    public Color[] Body(BuddyState s) => s switch
    {
        BuddyState.Waiting or BuddyState.Paused => [Gfx.Alpha(Hold, 0.85), Hold, HoldDeep],
        BuddyState.Error => [Gfx.Alpha(Cutaway, 0.85), Cutaway, Cutaway],
        _ => [CanopyHi, Canopy, CanopyDeep],
    };

    /// <summary>Glow colour, radius and drop (points) under the Drop.</summary>
    public (Color Color, double Radius, double Y) Glow(BuddyState s) => s switch
    {
        BuddyState.Waiting or BuddyState.Paused => (Gfx.Alpha(Hold, 0.45), 7, 4),
        BuddyState.Error => (Gfx.Alpha(Cutaway, 0.40), 6, 4),
        BuddyState.Working => (Gfx.Alpha(Canopy, 0.55), 10, 6),
        _ => (Gfx.Alpha(Canopy, 0.40), 6, 4),
    };

    static Color Hex(int rgb, double alpha = 1) =>
        Color.FromArgb((int)Math.Round(alpha * 255), (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
}
