using System.Text.RegularExpressions;

namespace Freefall.Core.Diagnostics;

/// <summary>
/// Scrubs text before it is kept in a log or shown in a report: key values
/// the app knows, anything shaped like an API key, auth headers, URL
/// credentials and the user's home folder (the Mac app's report redaction).
/// </summary>
public static partial class Redactor
{
    [GeneratedRegex(@"\b(sk-[A-Za-z0-9_\-]{12,}|sk-ant-[A-Za-z0-9_\-]{12,}|AIza[0-9A-Za-z_\-]{20,}|gsk_[A-Za-z0-9]{20,}|xai-[A-Za-z0-9]{20,})")]
    private static partial Regex KeyShaped();

    [GeneratedRegex(@"(?i)\b(authorization|x-api-key|api[-_]?key)(\s*[:=]\s*)(bearer\s+|basic\s+)?([^\s,;""']+)")]
    private static partial Regex AuthHeader();

    [GeneratedRegex(@"(?i)\b(bearer|basic)(\s+)(?!\[redacted\])([^\s,;""']+)")]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"(?i)\b([a-z][a-z0-9+.\-]*://)[^/\s:@]+:[^/\s@]+@")]
    private static partial Regex UrlCredentials();

    public static string Scrub(string text, IEnumerable<string>? secrets = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }
        foreach (var s in secrets ?? [])
        {
            if (s.Length >= 8)
            {
                text = text.Replace(s, "[key]", StringComparison.Ordinal);
            }
        }
        text = KeyShaped().Replace(text, "[key]");
        text = AuthHeader().Replace(text, m => m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value + "[redacted]");
        text = BearerToken().Replace(text, m => m.Groups[1].Value + m.Groups[2].Value + "[redacted]");
        text = UrlCredentials().Replace(text, m => m.Groups[1].Value + "[redacted]@");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 3)
        {
            text = text.Replace(home, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }

    [GeneratedRegex("\"[^\"\\n]{1,400}\"")]
    private static partial Regex Quoted();

    /// <summary>For a shared report: also blank quoted text (what the user typed, what an app said).</summary>
    public static string ForReport(string text, IEnumerable<string>? secrets = null) =>
        Quoted().Replace(Scrub(text, secrets), "\"…\"");
}
