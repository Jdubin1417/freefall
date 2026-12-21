using Freefall.Core.Providers;
using Freefall.Core.Secrets;
using Freefall.Core.Settings;

namespace Freefall.App.Views;

/// <summary>
/// Saving a pasted API key, as Settings and Onboarding both do it: checked first where
/// the brain will send it (<see cref="KeyChecker"/>), then kept in Windows Credential
/// Manager when the check allows it. The key itself is never shown or logged.
/// </summary>
internal static class KeyEntry
{
    /// <param name="Saved">The key is in Credential Manager now.</param>
    /// <param name="Message">What to tell the user.</param>
    /// <param name="OfferSaveAnyway">The company could not be reached: the user may save it unchecked.</param>
    /// <param name="Refused">The company refused the key, or Credential Manager did not keep it.</param>
    public sealed record Outcome(bool Saved, string Message, bool OfferSaveAnyway = false, bool Refused = false);

    /// <summary>The brain vendor a key belongs to ("" for speech services, which have no check).</summary>
    public static string VendorFor(string env) => ProviderCatalog.All.FirstOrDefault(p => p.KeyEnv == env)?.Vendor ?? "";

    public static async Task<Outcome> CheckAndSaveAsync(
        KeyChecker checker, ISecretStore secrets, string env, string key, AppSettings settings, CancellationToken ct)
    {
        var result = await checker.CheckAsync(VendorFor(env), key, settings, ct);
        if (result.Saves)
        {
            return Save(secrets, env, key, result.Message);
        }
        if (result.Verdict == KeyVerdict.NoCheck)
        {
            return Save(secrets, env, key, "Saved in Windows Credential Manager. Freefall has no check for this key.");
        }
        return new(false, result.Message, OfferSaveAnyway: result.Verdict == KeyVerdict.Unreachable, Refused: result.Verdict == KeyVerdict.Invalid);
    }

    public static Outcome Save(ISecretStore secrets, string env, string key, string message)
    {
        if (key.Trim().Length == 0)
        {
            return new(false, "Paste a key first.");
        }
        try
        {
            secrets.Set(env, key);
            return new(true, message);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException)
        {
            return new(false, "Windows Credential Manager did not keep the key: " + e.Message, Refused: true);
        }
    }
}
