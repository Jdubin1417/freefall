using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Freefall.Overlay.Marks;

/// <summary>
/// Parses the draw and point lines the session hands the overlay (protocol x-draw; a port of
/// the Mac app's <c>DrawParser</c> and <c>CommandParser</c> point lines):
/// <code>
/// box X Y W H ["label"] | box #N          circle X Y R | circle #N
/// ellipse X Y W H | ellipse #N            line X1 Y1 X2 Y2
/// arrow X1 Y1 X2 Y2 ["label"] | arrow #N  stroke X1 Y1 X2 Y2 ...
/// step K X Y ["label"] | step K #N        label X Y "text" | label #N "text"
/// card X Y "text" | card #N "text"        text X Y "text"
/// pen X Y DX DY ...    marker X Y DX DY ...
/// erase @id | erase X Y W H               clear
/// answer "markdown" | answer #N "..." | answer X Y "..."
/// point X Y ["label"] | point #N ["label"]
/// </code>
/// Options: @id, color=NAME|#RRGGBB[AA] (or a bare colour name), keep, icon=NAME, width=N,
/// speed=N|slow|normal|fast, straight.
/// </summary>
internal static partial class DrawParser
{
    public static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["rect"] = "box",
        ["rectangle"] = "box",
        ["oval"] = "ellipse",
        ["polyline"] = "stroke",
        ["highlighter"] = "marker",
        ["badge"] = "step",
        ["eraser"] = "erase",
        ["callout"] = "card",
    };

    /// <summary>Icons a drawing may not wear (they would pass a mark off as the system's).</summary>
    static readonly string[] RefusedIcons = ["apple.logo", "applelogo"];

    static readonly Dictionary<DrawShape, int> Counts = new()
    {
        [DrawShape.Box] = 4,
        [DrawShape.Highlight] = 4,
        [DrawShape.Ellipse] = 4,
        [DrawShape.Circle] = 3,
        [DrawShape.Line] = 4,
        [DrawShape.Arrow] = 4,
        [DrawShape.Label] = 2,
        [DrawShape.Card] = 2,
        [DrawShape.Text] = 2,
    };

    static string Needs(DrawShape s) => s switch
    {
        DrawShape.Box => "box needs X Y W H or #N",
        DrawShape.Highlight => "highlight needs X Y W H",
        DrawShape.Ellipse => "ellipse needs X Y W H or #N",
        DrawShape.Circle => "circle needs X Y R",
        DrawShape.Line => "line needs X1 Y1 X2 Y2",
        DrawShape.Arrow => "arrow needs X1 Y1 X2 Y2",
        DrawShape.Label => "label needs X Y \"text\" or #N \"text\"",
        DrawShape.Card => "card needs X Y \"text\" or #N \"text\"",
        DrawShape.Text => "text needs X Y \"text\"",
        DrawShape.Stroke => "stroke needs 2-48 points: X1 Y1 X2 Y2 ...",
        DrawShape.Pen => "pen needs X Y then moves DX DY",
        DrawShape.Marker => "marker needs X Y then moves DX DY",
        DrawShape.Step => "step needs K X Y or K #N",
        DrawShape.Erase => "erase needs @id or X Y W H",
        _ => "answer needs \"text\" (answer \"...\", answer #N \"...\", answer X Y \"...\")",
    };

    /// <summary>Parse one line. <paramref name="width"/> and <paramref name="height"/>: the frame it
    /// was written for (points must fall inside it); without them only negative points are refused.</summary>
    public static MarkParse Parse(string line, int? width = null, int? height = null)
    {
        var s = Clean(line ?? "");
        if (s.Length == 0)
        {
            return MarkParse.Bad("empty line");
        }
        var vm = VerbRx().Match(s);
        if (!vm.Success || (vm.Length < s.Length && char.IsDigit(s[vm.Length])))
        {
            return MarkParse.Bad("not a draw or point line");
        }
        var verbWord = vm.Value;
        var rest = s[vm.Length..].Trim(' ', '\t');
        var verbRaw = verbWord.ToLowerInvariant();
        var verb = Aliases.GetValueOrDefault(verbRaw, verbRaw);

        if (verb == "ink")
        {
            var sm = VerbRx().Match(rest);
            var sub = sm.Success ? rest[..sm.Length].ToLowerInvariant() : "";
            sub = Aliases.GetValueOrDefault(sub, sub);
            if (!sm.Success || !(sub == "clear" || DrawShapes.TryParse(sub, out _)) ||
                (sm.Length < rest.Length && char.IsDigit(rest[sm.Length])))
            {
                return MarkParse.Bad("ink needs a shape: box, circle, arrow, line, pen, clear...");
            }
            verb = sub;
            rest = rest[sm.Length..].Trim(' ', '\t');
        }

        bool InBounds(int x, int y) => width is int w && height is int h
            ? x >= 0 && x < w && y >= 0 && y < h
            : x >= 0 && y >= 0;

        if (verb == "point")
        {
            return rest.StartsWith('#') ? PointElement(rest) : PointAt(rest, InBounds);
        }
        if (verb == "clear")
        {
            return rest.Length == 0 ? MarkParse.Of(new ClearLine()) : MarkParse.Bad("clear takes nothing after it");
        }
        if (!DrawShapes.TryParse(verb, out var shape))
        {
            return MarkParse.Bad($"'{verbWord}' is not a draw or point line");
        }
        return Draw(shape, rest, width, height, InBounds);
    }

    static MarkParse PointAt(string rest, Func<int, int, bool> inBounds)
    {
        var m = PointXyRx().Match(rest);
        if (!m.Success)
        {
            return MarkParse.Bad("point needs X Y or #N");
        }
        var parts = m.Value.Split([' ', ',', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || Number(parts[0]) is not int x || Number(parts[1]) is not int y)
        {
            return MarkParse.Bad("point needs X Y");
        }
        if (!inBounds(x, y))
        {
            return MarkParse.Bad($"point {x},{y} outside screenshot");
        }
        return PointLabel(rest[m.Length..]) is { } label
            ? MarkParse.Of(new PointLine(x, y, null, label))
            : MarkParse.Bad("point X Y takes an optional quoted label: point X Y \"label\"");
    }

    static MarkParse PointElement(string rest)
    {
        var m = PointElementRx().Match(rest);
        if (!m.Success)
        {
            return MarkParse.Bad("point needs #N (an element id from the table)");
        }
        var n = int.Parse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        if (n < 1 || n > DrawLimits.MaxElementId)
        {
            return MarkParse.Bad($"no element #{n} in the table");
        }
        return PointLabel(rest[m.Length..]) is { } label
            ? MarkParse.Of(new PointLine(0, 0, n, label))
            : MarkParse.Bad("point #N takes an optional quoted label: point #N \"label\"");
    }

    /// <summary>An optional quoted label after a point: "" when absent, null when the tail is not one short quoted string.</summary>
    static string? PointLabel(string raw)
    {
        var tail = raw.Trim(' ', '\t');
        if (tail.StartsWith(':'))
        {
            tail = tail[1..].Trim(' ', '\t');
        }
        if (tail.Length == 0)
        {
            return "";
        }
        if (!Quoted(tail))
        {
            return null;
        }
        var text = OneLine(Unquote(tail));
        return Count(text) <= DrawLimits.MaxLabel && Printable(text, allowNewlines: false) ? text : null;
    }

    static MarkParse Draw(DrawShape shape, string rest, int? width, int? height, Func<int, int, bool> inBounds)
    {
        var verb = shape.Name();
        var toks = Tokens(rest);
        if (toks is null)
        {
            return MarkParse.Bad("unterminated quoted string");
        }
        if (shape == DrawShape.Answer && toks.Count > 0 && toks[0].StartsWith(':'))
        {
            toks[0] = toks[0][1..];
            if (toks[0].Length == 0)
            {
                toks.RemoveAt(0);
            }
        }
        var first = toks.Count > 0 ? toks[0] : "";
        var starts = first.Length > 0 && (Number(first) is not null || ElementRef(first) is not null || Quoted(first) ||
                                          (shape == DrawShape.Erase && first.StartsWith('@')));
        if (shape == DrawShape.Answer && toks.Count > 0 && !starts)
        {
            // `answer The menu is at the top`: the rest is the text.
            var body = rest.Trim(' ', '\t');
            if (body.StartsWith(':'))
            {
                body = body[1..].Trim(' ', '\t');
            }
            toks = ["\"" + body.Replace("\"", "\\\"", StringComparison.Ordinal) + "\""];
            first = toks[0];
            starts = true;
        }
        if (!starts)
        {
            return MarkParse.Bad(Needs(shape));
        }
        var spec = new DrawSpec(shape);
        var i = 0;
        var nums = new List<int>();
        if (shape == DrawShape.Step)
        {
            if (Number(first) is not int k)
            {
                return MarkParse.Bad(Needs(DrawShape.Step));
            }
            if (k < 1 || k > DrawLimits.MaxStep)
            {
                return MarkParse.Bad($"step number must be 1-{DrawLimits.MaxStep}");
            }
            spec.Step = k;
            i = 1;
        }
        if (i < toks.Count && ElementRef(toks[i]) is int n)
        {
            if (!shape.TakesElement())
            {
                return MarkParse.Bad($"{verb} takes coordinates, not #N");
            }
            if (n < 1 || n > DrawLimits.MaxElementId)
            {
                return MarkParse.Bad($"no element #{n} in the table");
            }
            spec.Element = n;
            i++;
        }
        else
        {
            while (i < toks.Count && Number(toks[i]) is int v)
            {
                nums.Add(v);
                i++;
            }
        }
        if (i < toks.Count && Quoted(toks[i]))
        {
            if (Text(toks[i], shape, out var text) is { } bad)
            {
                return MarkParse.Bad(bad);
            }
            if (!(shape.TakesLabel() || shape.NeedsText()))
            {
                return MarkParse.Bad($"{verb} takes no text");
            }
            spec.Text = text;
            i++;
        }
        if (Options(spec, toks.Skip(i)) is { } badOption)
        {
            return MarkParse.Bad(badOption);
        }
        if (shape.NeedsText() && spec.Text is null)
        {
            return MarkParse.Bad(Needs(shape));
        }
        if (spec.Element is null && Geometry(spec, nums, width, height, inBounds) is { } badGeometry)
        {
            return MarkParse.Bad(badGeometry);
        }
        if (spec.Text?.Length == 0)
        {
            spec.Text = null;
        }
        return MarkParse.Of(new DrawLine(spec));
    }

    /// <summary>Split on spaces and commas outside quotes; null when a quote is not closed.</summary>
    internal static List<string>? Tokens(string rest)
    {
        var list = new List<string>();
        var i = 0;
        while (true)
        {
            while (i < rest.Length && rest[i] is ' ' or '\t' or ',' or '\n')
            {
                i++;
            }
            if (i >= rest.Length)
            {
                return list;
            }
            if (rest[i] is '"' or '\'')
            {
                var q = rest[i];
                var j = i + 1;
                var closed = false;
                while (j < rest.Length)
                {
                    if (rest[j] == '\\')
                    {
                        j += 2;
                        continue;
                    }
                    if (rest[j] == q)
                    {
                        closed = true;
                        break;
                    }
                    j++;
                }
                if (!closed || j >= rest.Length)
                {
                    return null;
                }
                list.Add(rest[i..(j + 1)]);
                i = j + 1;
            }
            else
            {
                var j = i;
                while (j < rest.Length && rest[j] is not (' ' or '\t' or '\n' or ',' or '"' or '\''))
                {
                    j++;
                }
                list.Add(rest[i..j]);
                i = j;
            }
        }
    }

    static bool Quoted(string t) => t.Length >= 2 && t[0] is '"' or '\'' && t[^1] == t[0];

    /// <summary>A number token, rounded half to even (the brain's rounding); null outside Int32.</summary>
    internal static int? Number(string t)
    {
        if (!NumberRx().IsMatch(t) || !double.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var d) || d < int.MinValue || d > int.MaxValue)
        {
            return null;
        }
        return (int)Math.Round(d, MidpointRounding.ToEven);
    }

    static int? ElementRef(string t) =>
        ElementRx().IsMatch(t) ? int.Parse(t.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture) : null;

    /// <summary>The text of a quoted token: \" \' \\ \n \t are escapes, any other backslash stays.</summary>
    internal static string Unquote(string text)
    {
        var s = text.Trim(' ', '\t');
        if (!Quoted(s))
        {
            return s;
        }
        var inner = s[1..^1];
        var sb = new StringBuilder(inner.Length);
        for (var i = 0; i < inner.Length; i++)
        {
            var ch = inner[i];
            if (ch == '\\' && i + 1 < inner.Length)
            {
                var n = inner[i + 1];
                switch (n)
                {
                    case 'n':
                        sb.Append('\n');
                        break;
                    case 't':
                        sb.Append('\t');
                        break;
                    case '"' or '\'' or '\\':
                        sb.Append(n);
                        break;
                    default:
                        sb.Append('\\').Append(n);
                        break;
                }
                i++;
                continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    static string OneLine(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Characters as a person counts them (grapheme clusters).</summary>
    static int Count(string s) => new StringInfo(s).LengthInTextElements;

    static bool Printable(string s, bool allowNewlines)
    {
        foreach (var r in s.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(r);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format && !(allowNewlines && (r.Value == '\n' || r.Value == '\t')))
            {
                return false;
            }
        }
        return true;
    }

    static string? Text(string raw, DrawShape shape, out string text)
    {
        text = "";
        var t = Unquote(raw);
        var name = shape.Name();
        if (shape.IsCard())
        {
            var limit = shape == DrawShape.Card ? DrawLimits.MaxCard : DrawLimits.MaxAnswer;
            var s = t.Trim();
            if (s.Length == 0)
            {
                return $"{name} needs text";
            }
            if (Count(s) > limit)
            {
                return $"{name} text longer than {limit} chars";
            }
            if (!Printable(s, allowNewlines: true))
            {
                return $"{name} text has control characters";
            }
            var plain = StripLinks(s);
            if (AsksForSecret(plain))
            {
                return SecretRefusal(shape);
            }
            text = plain;
            return null;
        }
        var one = OneLine(t);
        var max = shape == DrawShape.Text ? DrawLimits.MaxText : DrawLimits.MaxLabel;
        if (shape.NeedsText() && one.Length == 0)
        {
            return $"{name} needs text";
        }
        if (Count(one) > max || !Printable(one, allowNewlines: false))
        {
            return $"{name} text must be 1-{max} printable chars on one line";
        }
        if (AsksForSecret(one))
        {
            return SecretRefusal(shape);
        }
        text = one;
        return null;
    }

    static string SecretRefusal(DrawShape shape) =>
        $"{shape.Name()} text asks for a password or code: Freefall never asks for one on screen";

    /// <summary>Text that asks the user for a credential (mirror of the brain's <c>draw._ASKS_SECRET</c>).</summary>
    public static bool AsksForSecret(string s) => SecretRx().IsMatch(s);

    /// <summary><c>[text](url)</c> becomes <c>text</c> and <c>&lt;scheme:...&gt;</c> its plain address: nothing drawn is a live link.</summary>
    public static string StripLinks(string s) => AutoLinkRx().Replace(MarkdownLinkRx().Replace(s, "$1"), "$1");

    static string? Options(DrawSpec spec, IEnumerable<string> opts)
    {
        var verb = spec.Shape.Name();
        foreach (var o in opts)
        {
            var eqAt = o.IndexOf('=', StringComparison.Ordinal);
            var eq = eqAt >= 0;
            var key = (eq ? o[..eqAt] : o).ToLowerInvariant();
            var value = eq ? o[(eqAt + 1)..] : "";
            if (o.StartsWith('@') || (key == "id" && eq))
            {
                var name = o.StartsWith('@') ? o[1..] : value;
                if (!IdRx().IsMatch(name))
                {
                    return $"bad id '{o}': 1-24 letters, digits, - or _";
                }
                spec.Id = name;
            }
            else if (key == "keep" && !eq)
            {
                spec.Keep = true;
            }
            else if (key == "straight" && !eq && spec.Shape == DrawShape.Arrow)
            {
                spec.Straight = true;
            }
            else if (((key == "color" || key == "colour") && eq) || (!eq && DrawLimits.Colors.Contains(key)))
            {
                var c = eq ? value : key;
                if (DrawLimits.Colors.Contains(c.ToLowerInvariant()))
                {
                    spec.Color = c.ToLowerInvariant();
                }
                else if (HexColorRx().IsMatch(c))
                {
                    if (c.Length == 9 && int.Parse(c.AsSpan(7), NumberStyles.HexNumber, CultureInfo.InvariantCulture) < DrawLimits.MinAlpha)
                    {
                        return $"color '{c}' is nearly invisible: alpha at least {DrawLimits.MinAlpha:x2}";
                    }
                    spec.Color = c.ToLowerInvariant();
                }
                else
                {
                    return $"unknown color '{c}': use a name (red, orange, yellow, green, mint, teal...) or #RRGGBB";
                }
            }
            else if (key == "icon" && eq && spec.Shape.TakesIcon())
            {
                if (!IconRx().IsMatch(value))
                {
                    return $"bad icon '{value}': an SF Symbol name like star.fill";
                }
                if (RefusedIcons.Contains(value))
                {
                    return $"icon '{value}' is not allowed: a drawing never wears the system's marks";
                }
                spec.Icon = value;
            }
            else if (key == "width" && eq && spec.Shape.TakesWidth())
            {
                if (Number(value) is not int w || w < 1 || w > DrawLimits.MaxWidth)
                {
                    return $"width must be 1-{DrawLimits.MaxWidth}";
                }
                spec.Width = w;
            }
            else if (key == "speed" && eq && spec.Shape.Paced())
            {
                int? sp = DrawLimits.SpeedPresets.TryGetValue(value.ToLowerInvariant(), out var preset) ? preset : Number(value);
                if (sp is not int speed || speed < DrawLimits.MinSpeed || speed > DrawLimits.MaxSpeed)
                {
                    return $"speed must be slow, normal, fast or {DrawLimits.MinSpeed}-{DrawLimits.MaxSpeed}";
                }
                spec.Speed = speed;
            }
            else
            {
                return $"unknown {verb} option '{o}'";
            }
        }
        return null;
    }

    static string? Geometry(DrawSpec spec, List<int> nums, int? w, int? h, Func<int, int, bool> inBounds)
    {
        var shape = spec.Shape;
        var verb = shape.Name();
        var n = nums.Count;
        if (Counts.TryGetValue(shape, out var count))
        {
            if (n != count)
            {
                return Needs(shape);
            }
        }
        else
        {
            switch (shape)
            {
                case DrawShape.Step when n != 2:
                    return Needs(DrawShape.Step);
                case DrawShape.Stroke when n % 2 != 0 || n < 4 || n > 2 * DrawLimits.MaxStrokePoints:
                    return Needs(DrawShape.Stroke);
                case DrawShape.Pen or DrawShape.Marker when n % 2 != 0 || n < 4 || n > 2 + 2 * DrawLimits.MaxInkMoves:
                    return $"{verb} needs X Y then 1-{DrawLimits.MaxInkMoves} moves DX DY";
                case DrawShape.Erase:
                    var byId = n == 0 && spec.Id is not null && spec.Color is null && !spec.Keep && spec.Icon is null;
                    if (!byId && (n != 4 || spec.Id is not null || spec.Color is not null || spec.Keep))
                    {
                        return Needs(DrawShape.Erase);
                    }
                    break;
                case DrawShape.Answer when n != 0 && n != 2:
                    return Needs(DrawShape.Answer);
            }
        }
        switch (shape)
        {
            case DrawShape.Box or DrawShape.Highlight or DrawShape.Ellipse:
            case DrawShape.Erase when n == 4:
                {
                    var (x, y, bw, bh) = (nums[0], nums[1], nums[2], nums[3]);
                    if (!inBounds(x, y))
                    {
                        return $"{verb} corner {x},{y} outside screenshot";
                    }
                    if (bw <= 0 || bh <= 0)
                    {
                        return $"{verb} needs positive W H";
                    }
                    if (w is int fw && h is int fh && ((long)x + bw > fw || (long)y + bh > fh))
                    {
                        return $"{verb} {x},{y} {bw}x{bh} runs outside screenshot";
                    }
                    break;
                }
            case DrawShape.Circle:
                if (!inBounds(nums[0], nums[1]))
                {
                    return $"circle centre {nums[0]},{nums[1]} outside screenshot";
                }
                if (nums[2] <= 0)
                {
                    return "circle needs a positive R";
                }
                if (w is int cw && h is int ch && nums[2] > Math.Max(cw, ch))
                {
                    return "circle R larger than the screenshot";
                }
                break;
            case DrawShape.Line or DrawShape.Arrow:
                if (!(inBounds(nums[0], nums[1]) && inBounds(nums[2], nums[3])))
                {
                    return $"{verb} point outside screenshot";
                }
                if (nums[0] == nums[2] && nums[1] == nums[3])
                {
                    return $"{verb} needs two different points";
                }
                break;
            case DrawShape.Stroke:
                for (var j = 0; j < n; j += 2)
                {
                    if (!inBounds(nums[j], nums[j + 1]))
                    {
                        return "stroke point outside screenshot";
                    }
                }
                break;
            case DrawShape.Pen or DrawShape.Marker:
                {
                    long cx = nums[0], cy = nums[1];
                    if (!inBounds(nums[0], nums[1]))
                    {
                        return $"{verb} start {cx},{cy} outside screenshot";
                    }
                    for (var j = 2; j < n; j += 2)
                    {
                        cx += nums[j];
                        cy += nums[j + 1];
                        if (cx < int.MinValue || cx > int.MaxValue || cy < int.MinValue || cy > int.MaxValue || !inBounds((int)cx, (int)cy))
                        {
                            return $"{verb} runs outside screenshot at {cx},{cy}";
                        }
                    }
                    break;
                }
            default:
                if (n == 2 && !inBounds(nums[0], nums[1]))
                {
                    return $"{verb} {nums[0]},{nums[1]} outside screenshot";
                }
                break;
        }
        spec.Nums = nums;
        return null;
    }

    /// <summary>Normalise a line as the command parser does: smart quotes, one list prefix, backticks, <c>verb(args)</c>.</summary>
    internal static string Clean(string line)
    {
        var s = line.Replace('\u201C', '"').Replace('\u201D', '"').Replace('\u201E', '"')
            .Replace('\u2018', '\'').Replace('\u2019', '\'').Trim(' ', '\t', '\r', '\n');
        var prefix = PrefixRx().Match(s);
        if (prefix.Success)
        {
            s = s[prefix.Length..];
        }
        s = s.TrimEnd('`').Trim(' ', '\t');
        var call = CallRx().Match(s);
        if (call.Success)
        {
            var open = s.IndexOf('(', StringComparison.Ordinal);
            var close = s.LastIndexOf(')');
            s = s[..open] + " " + s[(open + 1)..close];
        }
        return s;
    }

    [GeneratedRegex("^[A-Za-z_]+")]
    private static partial Regex VerbRx();

    [GeneratedRegex(@"^-?[0-9]+(?:\.[0-9]+)?$")]
    private static partial Regex NumberRx();

    [GeneratedRegex("^#[0-9]{1,6}$")]
    private static partial Regex ElementRx();

    [GeneratedRegex(@"^-?[0-9]+(?:\.[0-9]+)?[\s,]+-?[0-9]+(?:\.[0-9]+)?")]
    private static partial Regex PointXyRx();

    [GeneratedRegex(@"^#([0-9]{1,6})\b")]
    private static partial Regex PointElementRx();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,24}$")]
    private static partial Regex IdRx();

    [GeneratedRegex("^#(?:[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$")]
    private static partial Regex HexColorRx();

    [GeneratedRegex("^[a-z0-9.]{1,48}$")]
    private static partial Regex IconRx();

    [GeneratedRegex(@"\[([^\]\n]*)\]\(([^)\n]*)\)")]
    private static partial Regex MarkdownLinkRx();

    [GeneratedRegex(@"<([a-zA-Z][a-zA-Z0-9+.-]*:[^>\s]*)>")]
    private static partial Regex AutoLinkRx();

    [GeneratedRegex(@"\b(?:enter|type|give|send|share|tell|provide|paste|input|write|re-?enter|confirm|submit|say|read out|what(?:'s| is))\b[^.\n]{0,30}?\b(?:password|passcode|passphrase|pin|(?:verification|security|one[- ]time|2fa|login|sms|authentication) code)s?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretRx();

    [GeneratedRegex(@"^(?:[-*\u2022>]+\s*|[0-9]+[.)]\s+|`+)")]
    private static partial Regex PrefixRx();

    [GeneratedRegex(@"^([A-Za-z_]+)\((.*)\)\s*;?$", RegexOptions.Singleline)]
    private static partial Regex CallRx();
}
