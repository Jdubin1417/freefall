namespace Freefall.Core.Overlay;

/// <summary>
/// What the companion says when something goes wrong, in two sizes: a plain
/// line that fits the 40-character overlay label, and the full reason for the
/// answer card (the Mac app's <c>CompanionNotice</c>).
/// </summary>
public sealed record Notice
{
    public const int Limit = 40;

    public Notice(string shortText, string full)
    {
        Short = Fit(shortText);
        Full = full;
    }

    public string Short { get; }

    public string Full { get; }

    /// <summary>One line within <paramref name="limit"/> characters: whole words, then "…".</summary>
    public static string Fit(string text, int limit = Limit)
    {
        var one = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (one.Length <= limit)
        {
            return one;
        }
        var outText = "";
        foreach (var word in one.Split(' '))
        {
            var next = outText.Length == 0 ? word : outText + " " + word;
            if (next.Length > limit - 1)
            {
                break;
            }
            outText = next;
        }
        if (outText.Length == 0)
        {
            outText = one[..(limit - 1)];
        }
        outText = outText.TrimEnd(',', ';', ':', '-');
        return outText + "…";
    }

    const string KeyStep = "Re-enter the key in Settings > Models.";
    const string QuotaStep = "Wait a minute or pick another model.";
    const string SlowStep = "Try again, or pick a faster model.";
    const string NetworkStep = "Check your connection or proxy, then try again.";

    static readonly string[] Named =
        ["timeout", "stuck", "max_turns", "unverified", "instant", "insert", "agent_acting", "acting_lock", "audio", "audio_busy", "audio_empty", "capture_start"];

    static readonly string[] KnownSteps =
        [KeyStep, QuotaStep, SlowStep, NetworkStep, "Re-enter the key", "Wait a minute", "Try again in a minute", "Check your connection"];

    /// <summary>A plain line for an <c>error</c> event.</summary>
    public static Notice Error(string code, string message)
    {
        var msg = message.Trim();
        if (msg.Length > 0 && msg.Length <= Limit)
        {
            return new Notice(msg, WithNextStep(msg, code));
        }
        var shortText = code switch
        {
            "timeout" => "Took too long, so I stopped",
            "stuck" => "Stuck on the same step, so I stopped",
            "max_turns" => "Ran out of steps before finishing",
            "unverified" => "Done, but I could not confirm it",
            "instant" => "That command did not run",
            "insert" => "Insert did not run",
            "agent_acting" => "Another agent is acting",
            "acting_lock" => "Cannot create the acting lock",
            "audio" or "audio_busy" or "audio_empty" => "I could not hear that",
            "capture_start" => "Screen capture stopped",
            _ => ModelProblem(msg.ToLowerInvariant())?.Short ?? "That did not work",
        };
        return new Notice(shortText, WithNextStep(msg.Length == 0 ? shortText : msg, code));
    }

    static (string Short, string Step)? ModelProblem(string lower)
    {
        if (lower.Contains("401", StringComparison.Ordinal) || lower.Contains("403", StringComparison.Ordinal) ||
            lower.Contains("api key", StringComparison.Ordinal) || lower.Contains("unauthorized", StringComparison.Ordinal))
        {
            return ("The model refused the key", KeyStep);
        }
        if (lower.Contains("429", StringComparison.Ordinal) || lower.Contains("quota", StringComparison.Ordinal) ||
            lower.Contains("rate limit", StringComparison.Ordinal))
        {
            return ("The model is busy or out of quota", QuotaStep);
        }
        if (lower.Contains("timed out", StringComparison.Ordinal) || lower.Contains("took longer", StringComparison.Ordinal) ||
            lower.Contains("timeout", StringComparison.Ordinal))
        {
            return ("The model took too long", SlowStep);
        }
        if (lower.Contains("connect", StringComparison.Ordinal) || lower.Contains("network", StringComparison.Ordinal) ||
            lower.Contains("offline", StringComparison.Ordinal))
        {
            return ("Could not reach the model", NetworkStep);
        }
        return null;
    }

    static string WithNextStep(string full, string code)
    {
        if (Named.Contains(code) || ModelProblem(full.ToLowerInvariant()) is not { } p)
        {
            return full;
        }
        if (KnownSteps.Any(s => full.Contains(s, StringComparison.Ordinal)))
        {
            return full;
        }
        return full + (full.EndsWith('.') ? " " : ". ") + p.Step;
    }

    public static Notice Reconnecting(string reason, int attempt, int total)
    {
        var why = reason.Trim();
        return new Notice(
            "Lost the brain. Reconnecting",
            "Freefall lost its connection to the brain" + (why.Length == 0 ? "" : $" ({why})") +
            $". It is reconnecting by itself (try {attempt} of {total}). Nothing runs until it is back.");
    }

    public static readonly Notice Reconnected = new(
        "Back online",
        "Freefall is connected to the brain again. A task that was running when the connection dropped was stopped; ask again to run it.");

    public static Notice GaveUp(string reason, int tries)
    {
        var why = reason.Trim();
        return new Notice(
            "Can't reach the brain",
            $"Freefall could not reach the brain after {tries} tries" + (why.Length == 0 ? "" : $" ({why})") +
            ". Check Settings > General, or ask again to try once more.");
    }

    public static readonly Notice LiveRefusedLocal = new(
        "Voice stays on this PC: Live is off",
        "To use Live, turn off Voice stays on this PC in Settings > Voice. Live streams your voice to its model.");

    public static readonly Notice LiveRefusedByBrain = new(
        "The brain keeps voice local: Live is off",
        "To use Live, pick a cloud speech-to-text in Settings > Voice. If you just changed it, try again in a moment.");

    public static readonly Notice StoppedByUser = new(
        "Stopped",
        "Everything stopped: nothing the agent held is still down, and the rest of the task was dropped. Ask again to start over.");
}

/// <summary>When to try the brain again after the connection drops: a few quick tries that back off.</summary>
public sealed class ReconnectPolicy(IReadOnlyList<double>? delays = null)
{
    public IReadOnlyList<double> Delays { get; } = delays ?? [0.5, 1, 2, 4, 8];

    public int Tries => Delays.Count;

    /// <summary>Seconds before try <paramref name="attempt"/> (1-based), or null when every try is used.</summary>
    public double? DelayBefore(int attempt) => attempt >= 1 && attempt <= Delays.Count ? Delays[attempt - 1] : null;
}
