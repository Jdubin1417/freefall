using System.Globalization;

namespace Freefall.Voice;

/// <summary>Settings > Voice > Speed (0 slow, 0.5 normal, 1 fast) as a SAPI rate (-4..4 of -10..10).</summary>
internal static class SpeechRate
{
    public static int ToSapi(double rate)
    {
        if (double.IsNaN(rate))
        {
            rate = 0.5;
        }
        return (int)Math.Round((Math.Clamp(rate, 0, 1) - 0.5) * 8, MidpointRounding.AwayFromZero);
    }
}

/// <summary>Which installed recognizer transcribes: the Settings > Voice language, else the
/// UI language, else the first installed one.</summary>
internal static class RecognizerChoice
{
    /// <summary>The index in <paramref name="installed"/> to use, or -1 when none is installed.</summary>
    public static int Pick(IReadOnlyList<CultureInfo> installed, string? language, CultureInfo ui)
    {
        if (installed.Count == 0)
        {
            return -1;
        }
        if (!string.IsNullOrWhiteSpace(language))
        {
            var wanted = language.Trim().Replace('_', '-');
            if (Match(installed, wanted) is var i and >= 0)
            {
                return i;
            }
        }
        if (Match(installed, ui.Name) is var j and >= 0)
        {
            return j;
        }
        return 0;
    }

    static int Match(IReadOnlyList<CultureInfo> installed, string name)
    {
        if (name.Length == 0)
        {
            return -1;
        }
        for (var i = 0; i < installed.Count; i++)
        {
            if (string.Equals(installed[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        // Same language, another region (en for en-US, en-GB for en-US).
        var lang = name.Split('-')[0];
        for (var i = 0; i < installed.Count; i++)
        {
            if (string.Equals(installed[i].TwoLetterISOLanguageName, lang, StringComparison.OrdinalIgnoreCase)
                || string.Equals(installed[i].Name.Split('-')[0], lang, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }
}
