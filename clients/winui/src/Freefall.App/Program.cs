using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Freefall.App;

/// <summary>
/// One Freefall per user: a second launch (the Start menu entry again)
/// brings up the first one's command box and exits.
/// </summary>
public static class Program
{
    const string InstanceKey = "Freefall.App.Main";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--self-check", StringComparer.OrdinalIgnoreCase))
        {
            return SelfCheck();
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var instance = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (!instance.IsCurrent)
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            instance.RedirectActivationToAsync(activation).AsTask().Wait(TimeSpan.FromSeconds(5));
            return 0;
        }
        instance.Activated += (_, _) => App.Current?.OnSecondLaunch();
        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App(args);
        });
        return 0;
    }

    /// <summary>
    /// The install check (check-msi.ps1): the client library loads with the
    /// ABI this app expects, the Windows App SDK runtime beside it answers and
    /// the app's resources (Freefall.pri: every window's XAML) are there.
    /// Opens no window, starts no brain, sends nothing. 0 on success.
    /// </summary>
    static int SelfCheck()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Freefall.pri")))
        {
            return 3;
        }
        try
        {
            var native = new Core.Interop.NativeClient();
            _ = AppInstance.GetCurrent();
            return native.ClientName.StartsWith("freefall-windows/", StringComparison.Ordinal) ? 0 : 2;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException or TypeLoadException or System.Runtime.InteropServices.COMException)
        {
            return 1;
        }
    }
}
