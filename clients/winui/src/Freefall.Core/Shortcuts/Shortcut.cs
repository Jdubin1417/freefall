namespace Freefall.Core.Shortcuts;

/// <summary>
/// A global shortcut such as <c>Ctrl+Alt+Space</c>: Windows hotkey modifiers
/// and a virtual-key code. Esc is never a shortcut: Esc twice always stops
/// everything and cannot be changed.
/// </summary>
public readonly record struct Shortcut(uint Modifiers, uint Key)
{
    public const uint Alt = 0x1;
    public const uint Control = 0x2;
    public const uint Shift = 0x4;
    public const uint Win = 0x8;
    public const uint NoRepeat = 0x4000;

    const uint VkEscape = 0x1B;

    static readonly Dictionary<string, uint> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = 0x20,
        ["Enter"] = 0x0D,
        ["Return"] = 0x0D,
        ["Tab"] = 0x09,
        ["Backspace"] = 0x08,
        ["Insert"] = 0x2D,
        ["Delete"] = 0x2E,
        ["Home"] = 0x24,
        ["End"] = 0x23,
        ["PageUp"] = 0x21,
        ["PageDown"] = 0x22,
        ["Left"] = 0x25,
        ["Up"] = 0x26,
        ["Right"] = 0x27,
        ["Down"] = 0x28,
        ["Pause"] = 0x13,
        ["`"] = 0xC0,
        [";"] = 0xBA,
        ["="] = 0xBB,
        [","] = 0xBC,
        ["-"] = 0xBD,
        ["."] = 0xBE,
        ["/"] = 0xBF,
        ["["] = 0xDB,
        ["\\"] = 0xDC,
        ["]"] = 0xDD,
        ["'"] = 0xDE,
    };

    /// <summary>Parse <c>Ctrl+Shift+Space</c>; null for an empty, unknown or refused shortcut.</summary>
    public static Shortcut? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        uint mods = 0;
        uint? key = null;
        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries))
        {
            if (part.Length == 0)
            {
                return null;
            }
            switch (part.ToUpperInvariant())
            {
                case "CTRL" or "CONTROL":
                    mods |= Control;
                    continue;
                case "ALT":
                    mods |= Alt;
                    continue;
                case "SHIFT":
                    mods |= Shift;
                    continue;
                case "WIN" or "WINDOWS":
                    mods |= Win;
                    continue;
            }
            if (key is not null)
            {
                return null; // two keys
            }
            key = KeyCode(part);
            if (key is null)
            {
                return null;
            }
        }
        // A bare key would swallow ordinary typing; Esc belongs to the stop gesture.
        if (key is null || mods == 0 || key == VkEscape)
        {
            return null;
        }
        return new Shortcut(mods, key.Value);
    }

    static uint? KeyCode(string part)
    {
        if (Named.TryGetValue(part, out var named))
        {
            return named;
        }
        if (part.Length == 1 && char.IsAsciiLetterOrDigit(part[0]))
        {
            return char.ToUpperInvariant(part[0]);
        }
        if (part.Length is 2 or 3 && (part[0] is 'F' or 'f') && int.TryParse(part[1..], out var f) && f is >= 1 and <= 24)
        {
            return (uint)(0x70 + f - 1);
        }
        return null;
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if ((Modifiers & Control) != 0)
        {
            parts.Add("Ctrl");
        }
        if ((Modifiers & Alt) != 0)
        {
            parts.Add("Alt");
        }
        if ((Modifiers & Shift) != 0)
        {
            parts.Add("Shift");
        }
        if ((Modifiers & Win) != 0)
        {
            parts.Add("Win");
        }
        parts.Add(KeyName(Key));
        return string.Join("+", parts);
    }

    static string KeyName(uint key)
    {
        foreach (var (name, code) in Named)
        {
            if (code == key && name is not "Return")
            {
                return name;
            }
        }
        if (key is >= 0x70 and <= 0x87)
        {
            return "F" + (key - 0x70 + 1);
        }
        return ((char)key).ToString();
    }

    /// <summary>
    /// The shortcut a key press makes (Settings > Shortcuts records one): the held
    /// modifiers and the virtual-key code of the key that went down. Null when it
    /// cannot be a shortcut: no modifier, a modifier key alone, Esc, or a key
    /// <see cref="Parse"/> does not name (so the saved text always reads back).
    /// </summary>
    public static Shortcut? FromKey(uint modifiers, uint virtualKey)
    {
        var mods = modifiers & (Alt | Control | Shift | Win);
        if (mods == 0 || virtualKey == VkEscape)
        {
            return null;
        }
        var s = new Shortcut(mods, virtualKey);
        return Parse(s.ToString()) == s ? s : null;
    }

    /// <summary>Two shortcuts that would take the same keys.</summary>
    public static bool Clash(Shortcut? a, Shortcut? b) => a is not null && b is not null && a.Value == b.Value;
}
