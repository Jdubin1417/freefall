using Microsoft.Win32;

namespace Freefall.App.Shell;

/// <summary>Start Freefall when the user signs in (HKCU Run key; no admin needed).</summary>
internal static class StartupRegistration
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "Freefall";

    public static bool IsOn()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(Name) is string;
    }

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (on)
        {
            key.SetValue(Name, $"\"{Environment.ProcessPath}\" --background");
        }
        else if (key.GetValue(Name) is not null)
        {
            key.DeleteValue(Name);
        }
    }
}
