using System.Text.RegularExpressions;

namespace Freefall.Core.Protocol;

/// <summary>Plain words for a command line, as the Mac app shows steps ("click 712 116" → "Clicked").</summary>
public static partial class StepWords
{
    [GeneratedRegex("\"((?:[^\"\\\\]|\\\\.)*)\"")]
    private static partial Regex Quoted();

    static string? Text(string line)
    {
        var m = Quoted().Match(line);
        return m.Success ? m.Groups[1].Value.Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal) : null;
    }

    static readonly Dictionary<string, string> Drawn = new(StringComparer.Ordinal)
    {
        ["box"] = "Drew a box",
        ["highlight"] = "Highlighted",
        ["circle"] = "Drew a circle",
        ["ellipse"] = "Drew an ellipse",
        ["line"] = "Drew a line",
        ["arrow"] = "Drew an arrow",
        ["stroke"] = "Drew a stroke",
        ["step"] = "Numbered a step",
        ["label"] = "Labelled",
        ["card"] = "Wrote a note",
        ["text"] = "Wrote",
        ["pen"] = "Drew",
        ["marker"] = "Marked",
        ["erase"] = "Erased a drawing",
        ["answer"] = "Wrote the answer",
    };

    public static string For(string line)
    {
        var trimmed = line.Trim();
        var parts = trimmed.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return line;
        }
        var verb = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1] : "";
        var text = Text(trimmed);
        var element = arg.StartsWith('#');
        return verb switch
        {
            "type" => text is null ? "Typed" : $"Typed \"{text}\"",
            "click" when element => "Pressed",
            "click" => "Clicked",
            "double" => "Double-clicked",
            "press" when element => "Pressed",
            "press" or "hotkey" => arg.Length > 0 ? $"Pressed {arg}" : "Pressed",
            "focus" => "Focused",
            "scroll" => "Scrolled",
            "drag" => "Dragged",
            "move" => "Moved",
            "hold" => $"Held {arg}",
            "release" => $"Let go of {arg}",
            "wait" => int.TryParse(arg, out var ms) ? $"Waited {ms} ms" : "Waited",
            "say" => text is null ? "Said something" : $"Said \"{text}\"",
            "done" => string.IsNullOrEmpty(text) ? "Done" : text,
            "inspect" => "Looked closer",
            "open" => text is null ? "Opened" : $"Opened {text}",
            "point" => string.IsNullOrEmpty(text) ? "Pointed" : $"Pointed at \"{text}\"",
            "clear" => "Cleared the drawings",
            "note" or "task" => text ?? line,
            _ when Drawn.TryGetValue(verb, out var drawn) => text is { Length: > 0 } && verb is "label" or "card" or "text" ? $"{drawn} \"{text}\"" : drawn,
            _ => line,
        };
    }
}
