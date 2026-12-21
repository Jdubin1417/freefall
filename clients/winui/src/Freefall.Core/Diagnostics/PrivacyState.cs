using Microsoft.Win32;

namespace Freefall.Core.Diagnostics;

/// <summary>Windows privacy switches the report can name (Settings > Privacy &amp; security).</summary>
public static class PrivacyState
{
    const string ConsentStore = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    /// <summary>The microphone switches as Windows keeps them: this device, apps for this user,
    /// and desktop apps (Freefall is one).</summary>
    public static string Microphone()
    {
        try
        {
            return Microphone(
                Read(Registry.LocalMachine, ConsentStore),
                Read(Registry.CurrentUser, ConsentStore),
                Read(Registry.CurrentUser, ConsentStore + @"\NonPackaged"));
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return "unknown";
        }
    }

    /// <summary>The words for the three switches' values (<c>Allow</c>, <c>Deny</c> or missing).</summary>
    public static string Microphone(string? device, string? apps, string? desktopApps)
    {
        const string where = " (Settings > Privacy & security > Microphone)";
        if (IsDeny(device))
        {
            return "off for this device" + where;
        }
        if (IsDeny(apps))
        {
            return "off for apps" + where;
        }
        if (IsDeny(desktopApps))
        {
            return "off for desktop apps" + where;
        }
        return device is null && apps is null && desktopApps is null ? "unknown" : "allowed";
    }

    static bool IsDeny(string? value) => string.Equals(value, "Deny", StringComparison.OrdinalIgnoreCase);

    static string? Read(RegistryKey root, string path)
    {
        using var key = root.OpenSubKey(path);
        return key?.GetValue("Value") as string;
    }
}
