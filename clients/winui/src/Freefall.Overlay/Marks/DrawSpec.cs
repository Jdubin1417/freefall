namespace Freefall.Overlay.Marks;

/// <summary>The draw shapes of protocol x-draw (aliases resolved).</summary>
internal enum DrawShape
{
    Box,
    Highlight,
    Circle,
    Ellipse,
    Line,
    Arrow,
    Stroke,
    Step,
    Label,
    Card,
    Text,
    Pen,
    Marker,
    Erase,
    Answer,
}

internal static class DrawShapes
{
    static readonly Dictionary<string, DrawShape> ByName =
        Enum.GetValues<DrawShape>().ToDictionary(s => s.ToString().ToLowerInvariant(), s => s, StringComparer.Ordinal);

    public static bool TryParse(string verb, out DrawShape shape) => ByName.TryGetValue(verb, out shape);

    public static string Name(this DrawShape s) => s switch
    {
        DrawShape.Box => "box",
        DrawShape.Highlight => "highlight",
        DrawShape.Circle => "circle",
        DrawShape.Ellipse => "ellipse",
        DrawShape.Line => "line",
        DrawShape.Arrow => "arrow",
        DrawShape.Stroke => "stroke",
        DrawShape.Step => "step",
        DrawShape.Label => "label",
        DrawShape.Card => "card",
        DrawShape.Text => "text",
        DrawShape.Pen => "pen",
        DrawShape.Marker => "marker",
        DrawShape.Erase => "erase",
        _ => "answer",
    };

    /// <summary>Shapes that also take <c>#N</c> (an element of the turn's table).</summary>
    public static bool TakesElement(this DrawShape s) =>
        s is DrawShape.Box or DrawShape.Highlight or DrawShape.Circle or DrawShape.Ellipse or DrawShape.Arrow
            or DrawShape.Step or DrawShape.Label or DrawShape.Card or DrawShape.Answer;

    public static bool TakesLabel(this DrawShape s) =>
        s is DrawShape.Box or DrawShape.Highlight or DrawShape.Circle or DrawShape.Ellipse or DrawShape.Arrow or DrawShape.Step;

    public static bool NeedsText(this DrawShape s) => s is DrawShape.Label or DrawShape.Card or DrawShape.Text or DrawShape.Answer;

    public static bool TakesWidth(this DrawShape s) =>
        s is DrawShape.Line or DrawShape.Arrow or DrawShape.Stroke or DrawShape.Pen or DrawShape.Marker
            or DrawShape.Box or DrawShape.Highlight or DrawShape.Circle or DrawShape.Ellipse;

    public static bool TakesIcon(this DrawShape s) => s is DrawShape.Label or DrawShape.Card or DrawShape.Step or DrawShape.Answer;

    public static bool Paced(this DrawShape s) => s is DrawShape.Stroke or DrawShape.Pen or DrawShape.Marker;

    /// <summary>Ink drawn at a pace, with the companion moving along it.</summary>
    public static bool IsInk(this DrawShape s) => s is DrawShape.Pen or DrawShape.Marker;

    public static bool IsCard(this DrawShape s) => s is DrawShape.Card or DrawShape.Answer;
}

/// <summary>One parsed draw line. Coordinates are frame pixels as written.</summary>
internal sealed class DrawSpec(DrawShape shape)
{
    public DrawShape Shape { get; } = shape;

    /// <summary>box/ellipse/erase X Y W H, circle X Y R, line/arrow X1 Y1 X2 Y2, stroke X1 Y1 ...,
    /// pen/marker X Y DX DY ..., step/label/card/text/answer X Y. Empty with an element or for <c>answer "..."</c>.</summary>
    public IReadOnlyList<int> Nums { get; set; } = [];

    public int? Element { get; set; }

    /// <summary>K of <c>step K ...</c>.</summary>
    public int? Step { get; set; }

    /// <summary>The label, or the text of label, card, text and answer.</summary>
    public string? Text { get; set; }

    public string? Id { get; set; }

    public string? Color { get; set; }

    public bool Keep { get; set; }

    public string? Icon { get; set; }

    public int? Width { get; set; }

    public int? Speed { get; set; }

    public bool Straight { get; set; }
}

internal static class DrawLimits
{
    public const int MaxLabel = 120;
    public const int MaxText = 120;
    public const int MaxCard = 600;
    public const int MaxAnswer = 4000;
    public const int MaxStrokePoints = 48;
    public const int MaxInkMoves = 64;
    public const int MaxStep = 99;
    public const int MaxWidth = 24;
    public const int MinSpeed = 50;
    public const int MaxSpeed = 4000;
    public const int MaxElementId = 100_000;

    /// <summary>Drawings on screen at once (the oldest one not kept goes first) and kept ones.</summary>
    public const int MaxOnScreen = 24;
    public const int MaxKept = 8;

    /// <summary>Seconds a drawing stays before it fades (unless kept).</summary>
    public const double Life = 6.0;

    /// <summary>Lowest alpha a #RRGGBBAA colour may have.</summary>
    public const int MinAlpha = 0x40;

    public static readonly IReadOnlyDictionary<string, int> SpeedPresets =
        new Dictionary<string, int>(StringComparer.Ordinal) { ["slow"] = 300, ["normal"] = 700, ["fast"] = 1600 };

    public static readonly IReadOnlyList<string> Colors =
        ["red", "orange", "yellow", "green", "mint", "teal", "cyan", "blue", "indigo", "purple", "pink", "brown", "gray", "white", "black"];

    /// <summary>Default pace (points per second) of paced shapes.</summary>
    public static int DefaultSpeed(DrawShape s) => s switch
    {
        DrawShape.Marker => 900,
        DrawShape.Stroke => 1400,
        _ => 700,
    };
}

/// <summary>What a mark line asks for.</summary>
internal abstract record MarkLine;

internal sealed record DrawLine(DrawSpec Spec) : MarkLine;

internal sealed record ClearLine : MarkLine;

/// <summary><c>point X Y ["label"]</c> or <c>point #N ["label"]</c> (then X and Y are 0).</summary>
internal sealed record PointLine(int X, int Y, int? Element, string Label) : MarkLine;

/// <summary>A parsed line, or why it was refused (without the <c>bad_command: </c> prefix).</summary>
internal readonly record struct MarkParse(MarkLine? Line, string? Error)
{
    public bool Ok => Line is not null;

    public static MarkParse Bad(string why) => new(null, why);

    public static MarkParse Of(MarkLine line) => new(line, null);
}
