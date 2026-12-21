namespace Freefall.Core.Settings;

/// <summary>
/// The first-run pages in order, as the Mac app's <c>OnboardingFlow</c>: Agent, What is
/// sent, Permissions, Voice, then an optional Practice. Progress is saved in
/// <see cref="AppSettings.OnboardingStep"/> by these keys, so a restart resumes where the
/// user was. Skip is offered on Agent and Voice only and never passes What is sent or
/// Permissions.
/// </summary>
public static class OnboardingFlow
{
    public const string Agent = "agent";
    public const string Share = "share";
    public const string Permissions = "permissions";
    public const string Voice = "voice";
    public const string Practice = "practice";

    static readonly string[] Order = [Agent, Share, Permissions, Voice, Practice];

    public static IReadOnlyList<string> Steps => Order;

    /// <summary>The saved step, or the first page when none (or an unknown one) is saved.</summary>
    public static string Resume(string? saved)
    {
        var key = (saved ?? "").Trim().ToLowerInvariant();
        return Array.IndexOf(Order, key) >= 0 ? key : Agent;
    }

    /// <summary>The page after <paramref name="step"/>; null after the last one.</summary>
    public static string? Next(string step)
    {
        var i = Array.IndexOf(Order, Resume(step));
        return i + 1 < Order.Length ? Order[i + 1] : null;
    }

    /// <summary>The page before <paramref name="step"/>; null on the first one.</summary>
    public static string? Back(string step)
    {
        var i = Array.IndexOf(Order, Resume(step));
        return i > 0 ? Order[i - 1] : null;
    }

    /// <summary>Where Skip goes (the next gate, else Practice); null where Skip is not offered.</summary>
    public static string? SkipTarget(string step) => Resume(step) switch
    {
        Agent => Share,
        Voice => Practice,
        _ => null,
    };

    /// <summary>The page's short name.</summary>
    public static string Name(string step) => Resume(step) switch
    {
        Share => "What is sent",
        Permissions => "Permissions",
        Voice => "Voice",
        Practice => "Practice",
        _ => "Agent",
    };

    /// <summary>"Step 1 of 3: Agent" (Agent and What is sent are one step), or "Practice, optional".</summary>
    public static string Position(string step) => Resume(step) switch
    {
        Agent or Share => "Step 1 of 3: Agent",
        Permissions => "Step 2 of 3: Permissions",
        Voice => "Step 3 of 3: Voice",
        _ => "Practice, optional",
    };
}
