using System.Drawing;
using System.Globalization;

namespace Freefall.Overlay.Marks;

/// <summary>Drawing colours by name or <c>#RRGGBB[AA]</c>.</summary>
internal static class DrawColor
{
    /// <summary>The default ink: a vivid blue-teal that reads on light and dark apps.</summary>
    public static readonly Color Default = Color.FromArgb(0xFF, 0x12, 0x9E, 0xE6);

    static readonly Dictionary<string, int> Names = new(StringComparer.Ordinal)
    {
        ["red"] = 0xFF3B30,
        ["orange"] = 0xFF9500,
        ["yellow"] = 0xFFCC00,
        ["green"] = 0x34C759,
        ["mint"] = 0x00C7BE,
        ["teal"] = 0x30B0C7,
        ["cyan"] = 0x32ADE6,
        ["blue"] = 0x007AFF,
        ["indigo"] = 0x5856D6,
        ["purple"] = 0xAF52DE,
        ["pink"] = 0xFF2D55,
        ["brown"] = 0xA2845E,
        ["gray"] = 0x8E8E93,
        ["white"] = 0xFFFFFF,
        ["black"] = 0x000000,
    };

    /// <summary>The colour a spec names, or null (then the default). Never fainter than the parser's alpha floor.</summary>
    public static Color? Parse(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return null;
        }
        var name = s.ToLowerInvariant();
        if (Names.TryGetValue(name, out var rgb))
        {
            return Color.FromArgb(0xFF, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        }
        if (name.Length is not (7 or 9) || name[0] != '#' ||
            !uint.TryParse(name.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
        {
            return null;
        }
        if (name.Length == 7)
        {
            return Color.FromArgb(0xFF, (int)((v >> 16) & 0xFF), (int)((v >> 8) & 0xFF), (int)(v & 0xFF));
        }
        var a = Math.Max((int)(v & 0xFF), DrawLimits.MinAlpha);
        return Color.FromArgb(a, (int)((v >> 24) & 0xFF), (int)((v >> 16) & 0xFF), (int)((v >> 8) & 0xFF));
    }

    public static Color Resolve(string? s) => Parse(s) ?? Default;
}
