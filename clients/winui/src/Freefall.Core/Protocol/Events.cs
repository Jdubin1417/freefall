using System.Text.Json;

namespace Freefall.Core.Protocol;

/// <summary>
/// One event from the native session (kind 1 of the FFI callback): a brain
/// envelope exactly as the brain sent it (<c>{type, id, session, ts, data}</c>),
/// or a client note the Rust session adds (<c>{type: "client.*" | "host.*", ...}</c>).
/// </summary>
public abstract record SessionEvent;

public sealed record UnknownEvent(string Type) : SessionEvent;

// ---------------------------------------------------------------- brain -> client

public sealed record SessionCreated(
    string Session,
    string Brain,
    string? Provider,
    string? Decider,
    string? Stt,
    bool? VoiceLocal,
    bool? Routines,
    string RawData) : SessionEvent;

public sealed record LabelUpdated(string Label, string? Detail) : SessionEvent;

public sealed record WireCommand(string CmdId, string Line, int? FrameSeq, string? Mode);

public sealed record CommandsBatch(IReadOnlyList<WireCommand> Commands) : SessionEvent;

public sealed record SafetyUpdate(
    bool Finished,
    string CmdId,
    double? Risk,
    string? Outcome,
    string? Reason,
    double[]? Target,
    int? FrameSeq,
    bool Withdrawn) : SessionEvent;

public sealed record ConfirmRequest(string ConfirmId, string? CmdId, string Summary, double CountdownS) : SessionEvent;

public sealed record InkDraw(string Shape, JsonElement Params, string? Color, int? TtlMs) : SessionEvent;

public sealed record Say(string Text) : SessionEvent;

public sealed record TaskUpdated(
    string TaskId,
    string State,
    string Title,
    IReadOnlyList<string> Notes,
    string? Origin,
    string? RoutineJson) : SessionEvent;

public sealed record ClockReport(
    string CmdId,
    double? Observe,
    double? Network,
    double? Inference,
    double? Line,
    double? Dispatch,
    double? App,
    double? Feedback) : SessionEvent;

public sealed record BrainError(string Code, string Message, bool SpeechFallback) : SessionEvent;

public sealed record LiveState(bool On, string? Provider, double? Fps, string? Error) : SessionEvent;

public sealed record LiveTranscript(string Role, string Text, bool Final) : SessionEvent;

public sealed record LiveActivity(string Who, bool Active, bool Interrupted) : SessionEvent;

// ---------------------------------------------------------------- client notes

/// <summary>How one frame's pixels map to global (physical) screen pixels.</summary>
public readonly record struct FrameMapping(double X, double Y, double W, double H, int FrameWidth, int FrameHeight)
{
    /// <summary>The centre of frame pixel (px, py) on screen, as the Rust session maps it.</summary>
    public (double X, double Y) ToGlobal(double px, double py) =>
        (X + (px + 0.5) * ScaleX, Y + (py + 0.5) * ScaleY);

    /// <summary>Screen pixels per frame pixel, across.</summary>
    public double ScaleX => W / FrameWidth;

    /// <summary>Screen pixels per frame pixel, down.</summary>
    public double ScaleY => H / FrameHeight;

    public bool IsValid => FrameWidth > 0 && FrameHeight > 0 && W > 0 && H > 0;
}

public sealed record FrameSent(int Seq, int Display, FrameMapping Mapping, bool Private) : SessionEvent;

public sealed record CommandActing(string CmdId, string Line, double[]? Point) : SessionEvent;

public sealed record CommandExecuted(string CmdId, string Line, bool Ok, string? Error, string? Via) : SessionEvent;

public sealed record MarkElement(int N, string Role, int X, int Y, int W, int H);

/// <summary>A draw or point line for the overlay; the session waits for MarkDone.</summary>
public sealed record MarkRequest(
    string CmdId,
    string Line,
    string Verb,
    int? FrameSeq,
    FrameMapping? Mapping,
    MarkElement? Element,
    string Mode) : SessionEvent;

public sealed record ConfirmAnswered(string ConfirmId, bool Approved, string By) : SessionEvent;

public sealed record InputNacked(string Scope, IReadOnlyList<string> CmdIds, IReadOnlyList<string> Released) : SessionEvent;

public sealed record ClientLog(string Line) : SessionEvent;

public sealed record EscapePressed : SessionEvent;

public sealed record HostOpened(string Session, bool Verified, string Brain, string Mode, string? Private) : SessionEvent;

public sealed record HostEnded(string Exit, string? Error) : SessionEvent
{
    public bool StoppedByUser => Exit == "stopped";
}
