using Freefall.Core.Session;

namespace Freefall.App;

/// <summary>The words the command box, the tray and the disclosure use for the session's state.</summary>
internal static class StatusLine
{
    /// <summary>The short status next to the dot.</summary>
    public static string Status(SessionController s) => s.Connection switch
    {
        Connection.Off => "Not sending anything",
        Connection.StartingBrain => "Starting the brain…",
        Connection.Connecting => s.ConnectionDetail ?? "Connecting…",
        Connection.Unreachable => "Can't reach the brain",
        _ when s.Confirm is not null => "Waiting for you",
        _ when s.LiveOn => "Live",
        _ when s.Talking => "Listening",
        _ when s.CurrentTask is { Running: true } => string.IsNullOrWhiteSpace(s.Label) || s.Label == "Idle" ? "Working" : s.Label,
        _ => "Ready",
    };

    /// <summary>busy, waiting, ok, off or error: the dot's colour.</summary>
    public static string Tone(SessionController s) => s.Connection switch
    {
        Connection.Off => "off",
        Connection.Unreachable => "error",
        Connection.StartingBrain or Connection.Connecting => "waiting",
        _ when s.Confirm is not null => "waiting",
        _ when s.CurrentTask is { Running: true } || s.LiveOn || s.Talking => "busy",
        _ => "ok",
    };

    /// <summary>What is shared, and with whom: "Full screen → OpenAI (planner)".</summary>
    public static string Sharing(SessionController s)
    {
        if (s.Connection != Connection.Connected)
        {
            return s.Connection == Connection.Unreachable ? s.ConnectionDetail ?? "" : "Not sending anything.";
        }
        var what = s.PrivateApp is { Length: > 0 } app ? $"Only {app}" : "Full screen";
        var who = s.Recipients is { Names.Count: > 0 } r ? string.Join(", ", r.Names) : "this PC only";
        var verified = s.Verified ? "" : " · brain not started by this app";
        return $"{what} → {who}, only while it works{verified}";
    }

    public static string Tooltip(SessionController s)
    {
        var line = $"Freefall: {Status(s)}";
        if (s.Connection == Connection.Connected && s.Recipients is { Names.Count: > 0 } r)
        {
            line += " · sends to " + string.Join(", ", r.Names);
        }
        return line;
    }

    public static string ModeDescription(string mode) => mode switch
    {
        "dry-run" => "Shows what it would do. Nothing is clicked.",
        "background" => "Acts in the app you picked while you keep working. Your pointer stays put.",
        "guide" => "Explains, points and draws. You do the clicking; it never acts.",
        "drive" => "Uses your real mouse and keyboard. Move to take over.",
        _ => "",
    };
}
