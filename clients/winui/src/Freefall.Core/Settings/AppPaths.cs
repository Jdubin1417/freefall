namespace Freefall.Core.Settings;

/// <summary>Where the app keeps its files.</summary>
public static class AppPaths
{
    /// <summary><c>%LOCALAPPDATA%\Freefall</c>: settings, history, logs.</summary>
    public static string LocalData { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Freefall");

    /// <summary><c>%USERPROFILE%\.freefall</c>: shared with the brain and the command-line client
    /// (client-consent.json, memory.json).</summary>
    public static string UserData { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freefall");

    public static string Logs => Path.Combine(LocalData, "Logs");

    public static string History => Path.Combine(LocalData, "history.json");

    public static string Consent => Path.Combine(UserData, "client-consent.json");

    public static string Memory => Path.Combine(UserData, "memory.json");

    public static string Updates => Path.Combine(LocalData, "Updates");
}
