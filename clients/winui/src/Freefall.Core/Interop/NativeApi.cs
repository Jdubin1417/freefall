using System.Text.Json.Nodes;

namespace Freefall.Core.Interop;

/// <summary>What the app asks of a session (the FFI's <c>OpenConfig</c>).</summary>
public sealed record SessionOptions
{
    public string Brain { get; init; } = "ws://127.0.0.1:8765/v1/session";

    /// <summary>dry-run, background, guide or drive.</summary>
    public string Mode { get; init; } = "dry-run";

    /// <summary>Private mode: the app's executable name. Null: full screen.</summary>
    public string? Private { get; init; }

    public bool DriveConsent { get; init; }

    public string? OwnerToken { get; init; }

    public bool? Confirmations { get; init; }

    public double ConfirmWaitSeconds { get; init; } = 10;

    public IReadOnlyList<string> Capabilities { get; init; } = [];

    public bool Overlay { get; init; } = true;

    /// <summary>Fake backends: the fixture frame; nothing here is captured or touched.</summary>
    public bool Fake { get; init; }

    public string ToJson()
    {
        var o = new JsonObject
        {
            ["brain"] = Brain,
            ["mode"] = Mode,
            ["drive_consent"] = DriveConsent,
            ["confirm_wait_s"] = ConfirmWaitSeconds,
            ["capabilities"] = new JsonArray([.. Capabilities.Select(c => (JsonNode?)JsonValue.Create(c))]),
            ["overlay"] = Overlay,
            ["fake"] = Fake,
        };
        if (Private is not null)
        {
            o["private"] = Private;
        }
        if (OwnerToken is not null)
        {
            o["owner_token"] = OwnerToken;
        }
        if (Confirmations is bool c)
        {
            o["confirmations"] = c;
        }
        return o.ToJsonString();
    }
}

/// <summary>The commands a session takes (<c>ff_session_send</c>).</summary>
public static class SessionCommands
{
    public static string Text(string text, bool spoken = false, bool replay = false, bool routineOnly = false)
    {
        var o = new JsonObject { ["cmd"] = "text", ["text"] = text };
        if (spoken)
        {
            o["spoken"] = true;
        }
        if (replay)
        {
            o["replay"] = true;
        }
        if (routineOnly)
        {
            o["routine_only"] = true;
        }
        return o.ToJsonString();
    }

    /// <summary>One of the host events: task.activate/dismiss/finish, live.start/stop,
    /// input.audio.end, memory.set, routines.set, answer.insert, draw.event.</summary>
    public static string Event(string kind, JsonObject? data = null) =>
        new JsonObject { ["cmd"] = "event", ["kind"] = kind, ["data"] = data ?? [] }.ToJsonString();

    public static string Confirm(string confirmId, bool approved) =>
        new JsonObject { ["cmd"] = "confirm", ["confirm_id"] = confirmId, ["approved"] = approved }.ToJsonString();

    public static string MarkDone(string cmdId, bool ok, string? error = null)
    {
        var o = new JsonObject { ["cmd"] = "mark_done", ["cmd_id"] = cmdId, ["ok"] = ok };
        if (!ok)
        {
            o["error"] = error ?? "draw_refused";
        }
        return o.ToJsonString();
    }

    public static string Capture() => """{"cmd":"capture"}""";

    /// <summary>The Stop button: stops everything as Esc twice does, and the session ends.</summary>
    public static string Stop() => """{"cmd":"stop"}""";

    public static string Close() => """{"cmd":"close"}""";
}

/// <summary>A running session. Events arrive on the session's own thread.</summary>
public interface IClientSession : IDisposable
{
    /// <summary>False once the session has ended.</summary>
    bool Send(string commandJson);

    /// <summary>PCM16 24 kHz mono little endian. False once the session has ended.</summary>
    bool SendAudio(ReadOnlySpan<byte> pcm);
}

/// <summary>Where the app's brain goes for a URL (<c>ff_brain_place</c>).</summary>
public sealed record BrainPlace(bool Start, string Url, string? Moved, string? Error);

/// <summary>Who the brain sends the screen, text and audio to.</summary>
public sealed record RecipientList(IReadOnlyList<string> Names, string Line, string? Error);

/// <summary>An app with a visible window, for the Private mode picker.</summary>
public sealed record AppWindowInfo(string Name, uint Pid, string Title);

/// <summary>Password fields near a point, or why they could not be read.</summary>
public sealed record PasswordFields(IReadOnlyList<int[]> Rects, string? Error);

/// <summary>The native client (freefall_windows_ffi.dll), or a fake in tests.</summary>
public interface INativeClient
{
    string ClientName { get; }

    /// <summary>Start a session. Throws <see cref="SessionRefusedException"/> when the options are refused.</summary>
    IClientSession Open(SessionOptions options, Action<string> onJson, Action<byte[]> onVoice);

    BrainPlace PlaceBrain(string url);

    RecipientList Recipients(string sessionCreatedJson, string brainUrl, IReadOnlyDictionary<string, string> baseUrls);

    IReadOnlyList<AppWindowInfo> ListApps();

    PasswordFields PasswordRects(int x, int y, int waitMs);
}

public sealed class SessionRefusedException(string message) : Exception(message);
