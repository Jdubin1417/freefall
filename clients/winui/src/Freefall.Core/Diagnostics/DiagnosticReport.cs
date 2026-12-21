using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Freefall.Core.Brain;
using Freefall.Core.History;
using Freefall.Core.Providers;
using Freefall.Core.Secrets;
using Freefall.Core.Session;
using Freefall.Core.Settings;

namespace Freefall.Core.Diagnostics;

/// <summary>The last task, as the report shows it: never its title (the title is the request).</summary>
public sealed record DiagnosticTask(string State, string Mode, int Steps, double Seconds);

/// <summary>Everything "Copy a report" states, gathered by the app (<see cref="DiagnosticReport.Facts"/>).</summary>
public sealed record DiagnosticFacts
{
    public required string AppVersion { get; init; }

    /// <summary>Environment.OSVersion, e.g. "Microsoft Windows NT 10.0.26100.0".</summary>
    public required string Windows { get; init; }

    /// <summary>The OS and the app's architecture, e.g. "Arm64 (app X64)".</summary>
    public required string Architecture { get; init; }

    public string? Runtime { get; init; }

    /// <summary>The mode a session starts in (dry-run, background, guide, drive).</summary>
    public required string Mode { get; init; }

    public string CaptureMode { get; init; } = "screen";

    /// <summary>The model spec (vendor:model).</summary>
    public required string Model { get; init; }

    /// <summary>Whether the selected provider's key is saved; null when it needs none.</summary>
    public bool? KeySaved { get; init; }

    /// <summary>off, starting the brain, connecting, connected, or unreachable (why).</summary>
    public required string Connection { get; init; }

    public string? BrainUrl { get; init; }

    /// <summary>The brain proved it is the one this app started.</summary>
    public bool Verified { get; init; }

    public string? Microphone { get; init; }

    /// <summary>Privacy settings in force (capture, memory, voice), in plain words.</summary>
    public IReadOnlyList<string> PrivacyNotes { get; init; } = [];

    public DiagnosticTask? LastTask { get; init; }

    /// <summary>The problem the app showed last (its own words), if any.</summary>
    public string? LastProblem { get; init; }
}

/// <summary>
/// "Copy a report" (the Mac app's <c>DiagnosticReport</c> and <c>AppState+Report</c>): what a
/// person can paste into an issue so a "does not work" report arrives with evidence. It never
/// holds a key, the text of a request, or anything seen on screen:
/// <list type="bullet">
/// <item>facts are settings and states the app already shows (versions, mode, model, whether
/// a key is saved: yes or no, the brain's state);</item>
/// <item>the last task is its state, mode, step count and duration, never its title;</item>
/// <item>from the brain log only an allowlist of line shapes is kept (start and exit, notes,
/// task status, errors, Python tracebacks), each through <see cref="Redactor.ForReport"/> with
/// the saved keys, quoted text blanked. A finished task's summary (model text about the screen)
/// is dropped. Every other line is counted, not copied.</item>
/// </list>
/// </summary>
public static partial class DiagnosticReport
{
    /// <summary>What the user is told before copying.</summary>
    public const string Contents =
        "Copies the app and Windows versions, mode, model name, whether a key is saved, the brain's state, the last task's state, " +
        "and error lines from the brain log, for a GitHub issue. No keys, no request text and nothing seen on screen.";

    /// <summary>Log lines kept, newest last.</summary>
    public const int LogLines = 40;

    /// <summary>Log lines read to find them.</summary>
    public const int LogLinesRead = 400;

    const int LineLimit = 300;

    /// <summary>The report as plain text. <paramref name="log"/>: the brain log's last lines,
    /// oldest first. <paramref name="secrets"/>: every saved key (and the owner token), removed
    /// wherever they appear.</summary>
    public static string Text(DiagnosticFacts facts, IEnumerable<string> log, IEnumerable<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var keys = (secrets ?? []).Where(s => !string.IsNullOrEmpty(s)).Distinct().ToArray();
        string Clean(string s) => Scrub(s, keys);
        var out_ = new List<string>
        {
            "Freefall report (no keys, no request text, no screen content)",
            "",
            "App: " + Clean(facts.AppVersion),
            $"Windows: {Clean(facts.Windows)}, {Clean(facts.Architecture)}" + (facts.Runtime is { } rt ? ", " + Clean(rt) : ""),
            $"Mode: {Clean(facts.Mode)}, capture: {Clean(facts.CaptureMode)}",
            $"Model: {Clean(facts.Model)}, key saved: {(facts.KeySaved is { } saved ? YesNo(saved) : "not needed")}",
            $"Brain: {Clean(facts.Connection)}" + (facts.BrainUrl is { } url ? " at " + Clean(url) : "") + $", verified: {YesNo(facts.Verified)}",
        };
        if (facts.Microphone is { } mic)
        {
            out_.Add("Microphone: " + Clean(mic));
        }
        if (facts.PrivacyNotes.Count > 0)
        {
            out_.Add("Privacy: " + string.Join("; ", facts.PrivacyNotes.Select(Clean)));
        }
        if (facts.LastTask is { } t)
        {
            out_.Add(string.Create(CultureInfo.InvariantCulture,
                $"Last task: {Clean(t.State)}, {Clean(t.Mode)} mode, {t.Steps} steps, {t.Seconds:0.0} s"));
        }
        if (facts.LastProblem is { } problem)
        {
            out_.Add("Last problem: " + Clean(problem));
        }
        var (lines, left) = SafeLines(log ?? [], keys);
        out_.Add("");
        out_.Add($"--- brain.log: {lines.Count} lines kept, {left} left out ---");
        out_.AddRange(lines);
        return string.Join(Environment.NewLine, out_) + Environment.NewLine;
    }

    [GeneratedRegex(@"^\d{2}:\d{2}:\d{2} ")]
    private static partial Regex Timestamp();

    [GeneratedRegex(@"^task (\S+) (\w+)(?:: (.*))?$")]
    private static partial Regex TaskStatus();

    [GeneratedRegex(@"^[A-Za-z_][\w.]*(Error|Exception|Warning|Exit|Interrupt)\b")]
    private static partial Regex ExceptionLine();

    static readonly string[] KeptPrefixes =
    [
        // The brain's own lines.
        "brain listening", "freefall ", "provider ", "push to talk:", "refused ", "Could not ",
        "WARNING", "ERROR", "error:", "warning:", "note:",
        // The app's lines about the brain (BrainLog).
        "starting the brain", "the brain exited", "using the Freefall brain",
    ];

    /// <summary>The allowlisted lines (the last <paramref name="limit"/>), and how many other lines were left out.</summary>
    public static (IReadOnlyList<string> Lines, int Left) SafeLines(IEnumerable<string> log, IReadOnlyCollection<string> secrets, int limit = LogLines)
    {
        ArgumentNullException.ThrowIfNull(log);
        var kept = new List<string>();
        var left = 0;
        var inTraceback = false;
        foreach (var raw in log)
        {
            var line = (raw ?? "").TrimEnd('\r', '\n');
            if (line.Length == 0)
            {
                continue;
            }
            var stamp = Timestamp().Match(line) is { Success: true } m ? m.Value : "";
            var body = line[stamp.Length..];
            if (body.StartsWith("Traceback (most recent call last)", StringComparison.Ordinal))
            {
                inTraceback = true;
                kept.Add(stamp + body);
                continue;
            }
            if (inTraceback)
            {
                // Frames and source lines are indented; the next line is the exception itself.
                inTraceback = body.StartsWith(' ') || body.StartsWith('\t');
                kept.Add(Scrub(stamp + body, secrets));
                continue;
            }
            if (Allowed(body) is { } safe)
            {
                kept.Add(Scrub(stamp + safe, secrets));
            }
            else
            {
                left++;
            }
        }
        if (kept.Count > limit)
        {
            left += kept.Count - limit;
            kept = kept[^limit..];
        }
        return (kept, left);
    }

    /// <summary>The line to keep (maybe shortened), or null to leave it out.</summary>
    internal static string? Allowed(string line)
    {
        // "task 3 done: <summary>": the summary is the model's words about the screen. Keep the
        // status only. Other statuses keep their message up to its first ": ": what follows can
        // carry model or instruction text. A colon inside a word (openai:gpt-6-luna) is no separator.
        if (TaskStatus().Match(line) is { Success: true } m)
        {
            var head = $"task {m.Groups[1].Value} {m.Groups[2].Value}";
            if (m.Groups[2].Value == "done" || !m.Groups[3].Success)
            {
                return head;
            }
            var message = m.Groups[3].Value;
            var cut = message.IndexOf(": ", StringComparison.Ordinal);
            var first = (cut < 0 ? message : message[..cut]).Trim();
            return first.Length == 0 ? head : $"{head}: {first}";
        }
        if (KeptPrefixes.Any(p => line.StartsWith(p, StringComparison.Ordinal)))
        {
            return line;
        }
        return ExceptionLine().IsMatch(line) ? line : null;
    }

    [GeneratedRegex(@"""(?:[^""\\]|\\.?)*(?:""|$)")]
    private static partial Regex DoubleQuoted();

    [GeneratedRegex("“[^”]*(?:”|$)")]
    private static partial Regex CurlyQuoted();

    [GeneratedRegex(@"(^|[\s(\[=:])'(?:[^'\\]|\\.?)*(?:'|$)")]
    private static partial Regex SingleQuoted();

    /// <summary><see cref="Redactor.ForReport"/> (keys out, quoted text blanked, the home folder
    /// shortened), then quotes it leaves blanked too (escaped quotes, an unclosed quote to the end
    /// of the line, curly and single quotes), one line at most 300 characters.</summary>
    public static string Scrub(string line, IEnumerable<string> secrets)
    {
        var t = Redactor.ForReport(line ?? "", secrets);
        t = DoubleQuoted().Replace(t, "\"…\"");
        t = CurlyQuoted().Replace(t, "“…”");
        t = SingleQuoted().Replace(t, "$1'…'");
        return t.Length > LineLimit ? t[..(LineLimit - 1)] + "…" : t;
    }

    static string YesNo(bool b) => b ? "yes" : "no";

    // ------------------------------------------------------------ the app's side (AppState+Report)

    /// <summary>Every saved key: all of them, not only the current provider's, since the log may
    /// come from a brain that used another one.</summary>
    public static IReadOnlyList<string> SavedSecrets(ISecretStore secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var out_ = new List<string>();
        foreach (var name in ProviderCatalog.KeyEnvs)
        {
            try
            {
                if (secrets.Get(name) is { Length: > 0 } value)
                {
                    out_.Add(value);
                }
            }
            catch (Exception e) when (e is ArgumentException or System.ComponentModel.Win32Exception)
            {
                // A key that cannot be read cannot be in the report either.
            }
        }
        return out_;
    }

    static string ConnectionWords(Connection c, string? detail) => c switch
    {
        Connection.Off => "off",
        Connection.StartingBrain => "starting the brain",
        Connection.Connecting => "connecting",
        Connection.Connected => "connected",
        Connection.Unreachable => string.IsNullOrWhiteSpace(detail) ? "unreachable" : $"unreachable ({detail.Trim()})",
        _ => c.ToString(),
    };

    /// <summary>The privacy settings in force, in plain words (no app names, nothing typed).</summary>
    public static IReadOnlyList<string> PrivacyNotes(AppSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var notes = new List<string>
        {
            s.CaptureMode == "app" ? "Private mode (one app is captured)" : "full screen is captured",
            s.SeeFreefall ? "Freefall's windows are in the frames" : "Freefall's windows are left out of the frames",
            "memory " + (s.MemoryOn ? "on" : "off"),
        };
        if (s.VoiceLocal)
        {
            notes.Add("voice stays on this PC");
        }
        var stt = string.IsNullOrWhiteSpace(s.Stt) ? "off" : s.Stt.Trim();
        notes.Add("speech-to-text " + stt);
        return notes;
    }

    /// <summary>The facts from the app's state, read on the UI thread. The last task is the one
    /// on screen, else the newest in History.</summary>
    public static DiagnosticFacts Facts(
        AppSettings settings,
        SessionController session,
        ISecretStore secrets,
        string appVersion,
        HistoryEntry? lastFinished = null,
        string? microphone = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(secrets);
        var provider = ProviderCatalog.ByVendor(settings.Provider);
        bool? keySaved = null;
        if (provider.KeyEnv is { } keyName)
        {
            try
            {
                keySaved = secrets.Has(keyName);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                keySaved = false;
            }
        }
        DiagnosticTask? last = null;
        if (session.CurrentTask is { } current)
        {
            var end = current.Ended ?? now ?? DateTimeOffset.Now;
            last = new DiagnosticTask(current.State, session.Mode, current.Steps.Count, Math.Max(0, (end - current.Started).TotalSeconds));
        }
        else if (lastFinished is { } h)
        {
            last = new DiagnosticTask(h.State, h.Mode, h.Steps.Count, Math.Max(0, h.Duration.TotalSeconds));
        }
        return new DiagnosticFacts
        {
            AppVersion = appVersion,
            Windows = Environment.OSVersion.VersionString,
            Architecture = $"{RuntimeInformation.OSArchitecture} (app {RuntimeInformation.ProcessArchitecture})",
            Runtime = RuntimeInformation.FrameworkDescription,
            Mode = settings.EffectiveMode,
            CaptureMode = settings.CaptureMode,
            Model = settings.ProviderSpec,
            KeySaved = keySaved,
            Connection = ConnectionWords(session.Connection, session.ConnectionDetail),
            BrainUrl = settings.BrainUrl,
            Verified = session.Verified,
            Microphone = microphone ?? PrivacyState.Microphone(),
            PrivacyNotes = PrivacyNotes(settings),
            LastTask = last,
            LastProblem = session.Problem?.Full,
        };
    }

    /// <summary>
    /// The report for "Copy a report". Saved keys (and <paramref name="extraSecrets"/>, such as
    /// the brain's owner token) are read only to remove them from it.
    /// </summary>
    public static string Build(
        AppSettings settings,
        SessionController session,
        ISecretStore secrets,
        BrainLog log,
        string appVersion,
        HistoryStore? history = null,
        IEnumerable<string>? extraSecrets = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        var finished = history?.Entries;
        var facts = Facts(settings, session, secrets, appVersion, finished is { Count: > 0 } ? finished[0] : null);
        var keys = SavedSecrets(secrets).Concat(extraSecrets ?? []).ToList();
        return Text(facts, log.LastLines(LogLinesRead), keys);
    }
}
