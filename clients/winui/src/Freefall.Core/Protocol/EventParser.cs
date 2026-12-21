using System.Globalization;
using System.Text.Json;

namespace Freefall.Core.Protocol;

/// <summary>Turns one JSON event from the native session into a <see cref="SessionEvent"/>.</summary>
public static class EventParser
{
    public static SessionEvent Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var type = Str(root, "type") ?? "";
        // Brain envelopes carry their payload in `data`; client notes are flat.
        var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;
        return type switch
        {
            "session.created" => new SessionCreated(
                Str(data, "session") ?? "",
                Str(data, "brain") ?? "",
                Str(data, "provider"),
                Str(data, "decider"),
                Str(data, "stt"),
                Bool(data, "voice_local"),
                Bool(data, "routines"),
                data.GetRawText()),
            "computer.label.updated" => new LabelUpdated(Str(data, "label") ?? "", Str(data, "detail")),
            "computer.commands" => Commands(data),
            "computer.safety.started" or "computer.safety.finished" => new SafetyUpdate(
                type.EndsWith("finished", StringComparison.Ordinal),
                Str(data, "cmd_id") ?? "",
                Num(data, "risk"),
                Str(data, "outcome"),
                Str(data, "reason"),
                Point(data, "target"),
                Int(data, "frame_seq"),
                Bool(data, "withdrawn") ?? false),
            "confirm.request" => new ConfirmRequest(
                Str(data, "confirm_id") ?? "",
                Str(data, "cmd_id"),
                Str(data, "summary") ?? "",
                Num(data, "countdown_s") ?? 10),
            "ink.draw" => new InkDraw(
                Str(data, "shape") ?? "",
                data.TryGetProperty("params", out var p) ? p.Clone() : default,
                Str(data, "color"),
                Int(data, "ttl_ms")),
            "say" => new Say(Str(data, "text") ?? ""),
            "task.updated" => new TaskUpdated(
                Id(data, "task_id"),
                Str(data, "state") ?? "",
                Str(data, "title") ?? "",
                Notes(data),
                Str(data, "origin"),
                data.TryGetProperty("routine", out var r) && r.ValueKind == JsonValueKind.Object ? r.GetRawText() : null),
            "clock.report" => new ClockReport(
                Str(data, "cmd_id") ?? "",
                Num(data, "obs"),
                Num(data, "net"),
                Num(data, "inf"),
                Num(data, "line"),
                Num(data, "disp"),
                Num(data, "app"),
                Num(data, "fb")),
            "error" => new BrainError(
                Str(data, "code") ?? "error",
                Str(data, "message") ?? "",
                Bool(data, "speech_fallback") ?? false),
            "live.state" => new LiveState(Bool(data, "on") ?? false, Str(data, "provider"), Num(data, "fps"), Str(data, "error")),
            "live.transcript" => new LiveTranscript(Str(data, "role") ?? "", Str(data, "text") ?? "", Bool(data, "final") ?? false),
            "live.activity" => new LiveActivity(Str(data, "who") ?? "", Bool(data, "active") ?? false, Bool(data, "interrupted") ?? false),
            "client.frame" => Frame(root),
            "client.acting" => new CommandActing(Str(root, "cmd_id") ?? "", Str(root, "line") ?? "", Point(root, "point")),
            "client.executed" => new CommandExecuted(
                Str(root, "cmd_id") ?? "",
                Str(root, "line") ?? "",
                Bool(root, "ok") ?? false,
                Str(root, "error"),
                root.TryGetProperty("observed", out var o) && o.ValueKind == JsonValueKind.Object ? Str(o, "via") : null),
            "client.mark" => Mark(root),
            "client.confirm" => new ConfirmAnswered(Str(root, "confirm_id") ?? "", Bool(root, "approved") ?? false, Str(root, "by") ?? ""),
            "client.nack" => new InputNacked(Str(root, "scope") ?? "", Strings(root, "cmd_ids"), Strings(root, "released")),
            "client.log" => new ClientLog(Str(root, "line") ?? ""),
            "client.escape" => new EscapePressed(),
            "host.opened" => new HostOpened(
                Str(root, "session") ?? "",
                Bool(root, "verified") ?? false,
                Str(root, "brain") ?? "",
                Str(root, "mode") ?? "dry-run",
                Str(root, "private")),
            "host.ended" => new HostEnded(Str(root, "exit") ?? "error", Str(root, "error")),
            _ => new UnknownEvent(type),
        };
    }

    static CommandsBatch Commands(JsonElement data)
    {
        var list = new List<WireCommand>();
        var batchSeq = Int(data, "frame_seq");
        if (data.TryGetProperty("cmds", out var cmds) && cmds.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cmds.EnumerateArray())
            {
                list.Add(new WireCommand(
                    Str(c, "cmd_id") ?? "",
                    Str(c, "line") ?? "",
                    Int(c, "frame_seq") ?? Int(c, "seq") ?? batchSeq,
                    Str(c, "mode")));
            }
        }
        return new CommandsBatch(list);
    }

    static FrameSent Frame(JsonElement root) =>
        new(Int(root, "seq") ?? 0, Int(root, "display") ?? 1, Mapping(root) ?? default, Bool(root, "private") ?? false);

    static MarkRequest Mark(JsonElement root)
    {
        MarkElement? element = null;
        if (root.TryGetProperty("element", out var e) && e.ValueKind == JsonValueKind.Object)
        {
            element = new MarkElement(
                Int(e, "n") ?? 0,
                Str(e, "role") ?? "",
                Int(e, "x") ?? 0,
                Int(e, "y") ?? 0,
                Int(e, "w") ?? 0,
                Int(e, "h") ?? 0);
        }
        return new MarkRequest(
            Str(root, "cmd_id") ?? "",
            Str(root, "line") ?? "",
            Str(root, "verb") ?? "",
            Int(root, "frame_seq"),
            Mapping(root),
            element,
            Str(root, "mode") ?? "dry-run");
    }

    static FrameMapping? Mapping(JsonElement root)
    {
        if (!root.TryGetProperty("region", out var region) || region.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("frame", out var frame) || frame.ValueKind != JsonValueKind.Array ||
            region.GetArrayLength() != 4 || frame.GetArrayLength() != 2)
        {
            return null;
        }
        var m = new FrameMapping(
            region[0].GetDouble(),
            region[1].GetDouble(),
            region[2].GetDouble(),
            region[3].GetDouble(),
            frame[0].GetInt32(),
            frame[1].GetInt32());
        return m.IsValid ? m : null;
    }

    static IReadOnlyList<string> Notes(JsonElement data)
    {
        if (!data.TryGetProperty("notes", out var n))
        {
            return [];
        }
        return n.ValueKind switch
        {
            JsonValueKind.String => [n.GetString() ?? ""],
            JsonValueKind.Array => [.. n.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "")],
            _ => [],
        };
    }

    static IReadOnlyList<string> Strings(JsonElement root, string name) =>
        root.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? [.. a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "")]
            : [];

    static double[]? Point(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var v))
        {
            return null;
        }
        if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 2)
        {
            return [v[0].GetDouble(), v[1].GetDouble()];
        }
        if (v.ValueKind == JsonValueKind.Object && Num(v, "x") is double x && Num(v, "y") is double y)
        {
            return [x, y];
        }
        return null;
    }

    /// <summary>A task id is a number or a string on the wire; kept as text.</summary>
    static string Id(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.Number => v.GetRawText(),
                JsonValueKind.String => v.GetString() ?? "",
                _ => "",
            }
            : "";

    internal static string? Str(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    internal static bool? Bool(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    internal static double? Num(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : null;

    internal static int? Int(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? (int)Math.Round(v.GetDouble(), MidpointRounding.ToEven)
            : null;

    /// <summary>Invariant number text for JSON built by hand.</summary>
    internal static string Invariant(double v) => v.ToString("R", CultureInfo.InvariantCulture);
}
