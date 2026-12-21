using System.Text;
using System.Text.RegularExpressions;

namespace Freefall.Overlay.Marks;

internal enum AnswerBlockKind
{
    Paragraph,
    Heading,
    Bullet,
    Numbered,
    Code,
    Rule,
}

/// <summary>One block of the written answer: headings, paragraphs, bullets, numbered steps, code and rules.</summary>
internal sealed partial record AnswerBlock(AnswerBlockKind Kind, string Text, int Level = 0, int Number = 0)
{
    /// <summary>A small Markdown subset (a port of the Mac app's <c>AnswerBlock.parse</c>).</summary>
    public static IReadOnlyList<AnswerBlock> Parse(string text)
    {
        var list = new List<AnswerBlock>();
        var para = new List<string>();
        List<string>? code = null;
        void Flush()
        {
            if (para.Count > 0)
            {
                list.Add(new AnswerBlock(AnswerBlockKind.Paragraph, string.Join(' ', para)));
                para.Clear();
            }
        }
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim(' ', '\t');
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                if (code is not null)
                {
                    list.Add(new AnswerBlock(AnswerBlockKind.Code, string.Join('\n', code)));
                    code = null;
                }
                else
                {
                    Flush();
                    code = [];
                }
                continue;
            }
            if (code is not null)
            {
                code.Add(raw);
                continue;
            }
            if (line.Length == 0)
            {
                Flush();
                continue;
            }
            Match m;
            if ((m = HeadingRx().Match(line)).Success)
            {
                Flush();
                list.Add(new AnswerBlock(AnswerBlockKind.Heading, line[m.Length..], m.Value.Count(c => c == '#')));
            }
            else if (line is "---" or "***")
            {
                Flush();
                list.Add(new AnswerBlock(AnswerBlockKind.Rule, ""));
            }
            else if ((m = BulletRx().Match(line)).Success)
            {
                Flush();
                list.Add(new AnswerBlock(AnswerBlockKind.Bullet, line[m.Length..]));
            }
            else if ((m = NumberedRx().Match(line)).Success)
            {
                Flush();
                var digits = new string([.. m.Value.TakeWhile(char.IsAsciiDigit)]);
                var n = int.TryParse(digits, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 1;
                list.Add(new AnswerBlock(AnswerBlockKind.Numbered, line[m.Length..], 0, n));
            }
            else
            {
                para.Add(line);
            }
        }
        if (code is not null)
        {
            list.Add(new AnswerBlock(AnswerBlockKind.Code, string.Join('\n', code)));
        }
        Flush();
        return list;
    }

    [GeneratedRegex(@"^#{1,3}\s+")]
    private static partial Regex HeadingRx();

    [GeneratedRegex(@"^[-*\u2022]\s+")]
    private static partial Regex BulletRx();

    [GeneratedRegex(@"^[0-9]{1,3}[.)]\s+")]
    private static partial Regex NumberedRx();
}

[Flags]
internal enum RunStyle
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Code = 4,
}

/// <summary>A run of inline text with one style.</summary>
internal readonly record struct TextRun(string Text, RunStyle Style);

/// <summary>Inline Markdown: <c>**bold**</c>, <c>__bold__</c>, <c>*italic*</c>, <c>_italic_</c> and <c>`code`</c>.
/// Links are already plain text (the parser strips them).</summary>
internal static class InlineMarkdown
{
    public static IReadOnlyList<TextRun> Parse(string s)
    {
        var runs = new List<TextRun>();
        var sb = new StringBuilder();
        var style = RunStyle.None;
        var italic = '*';
        void Emit()
        {
            if (sb.Length > 0)
            {
                runs.Add(new TextRun(sb.ToString(), style));
                sb.Clear();
            }
        }
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\\' && i + 1 < s.Length && s[i + 1] is '*' or '_' or '`' or '\\')
            {
                sb.Append(s[++i]);
                continue;
            }
            if (c == '`')
            {
                var close = s.IndexOf('`', i + 1);
                if (close > i + 1 && !style.HasFlag(RunStyle.Code))
                {
                    Emit();
                    runs.Add(new TextRun(s[(i + 1)..close], style | RunStyle.Code));
                    i = close;
                    continue;
                }
            }
            if ((c == '*' || c == '_') && i + 1 < s.Length && s[i + 1] == c)
            {
                var marker = new string(c, 2);
                if (style.HasFlag(RunStyle.Bold) || s.IndexOf(marker, i + 2, StringComparison.Ordinal) > i + 2)
                {
                    Emit();
                    style ^= RunStyle.Bold;
                    i++;
                    continue;
                }
            }
            else if (c is '*' or '_')
            {
                bool toggle;
                if (style.HasFlag(RunStyle.Italic))
                {
                    toggle = c == italic;
                }
                else
                {
                    // An opener needs text right after it and a closer later; snake_case stays as it is.
                    toggle = i + 1 < s.Length && !char.IsWhiteSpace(s[i + 1]) && s.IndexOf(c, i + 1) > i + 1 &&
                             (c == '*' || i == 0 || !char.IsLetterOrDigit(s[i - 1]));
                }
                if (toggle)
                {
                    Emit();
                    style ^= RunStyle.Italic;
                    italic = c;
                    continue;
                }
            }
            sb.Append(c);
        }
        Emit();
        return runs;
    }

    /// <summary>The text without its markers.</summary>
    public static string Plain(string s) => string.Concat(Parse(s).Select(r => r.Text));
}
