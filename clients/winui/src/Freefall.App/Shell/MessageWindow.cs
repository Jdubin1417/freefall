using System.Runtime.InteropServices;

namespace Freefall.App.Shell;

/// <summary>
/// A hidden top-level window on the UI thread that receives the tray icon's
/// messages and WM_HOTKEY (a message-only window would miss TaskbarCreated,
/// which Explorer broadcasts when it restarts).
/// </summary>
internal sealed class MessageWindow : IDisposable
{
    static readonly Dictionary<nint, MessageWindow> Windows = [];
    static bool _registered;
    const string ClassName = "Freefall.MessageWindow";

    public nint Handle { get; private set; }

    /// <summary>(message, wParam, lParam) -> handled.</summary>
    public event Func<uint, nint, nint, bool>? Message;

    public unsafe MessageWindow()
    {
        var instance = Native.GetModuleHandleW(null);
        if (!_registered)
        {
            var name = Marshal.StringToHGlobalUni(ClassName);
            var wc = new Native.WNDCLASSEXW
            {
                cbSize = sizeof(Native.WNDCLASSEXW),
                lpfnWndProc = &WndProc,
                hInstance = instance,
                lpszClassName = name,
            };
            if (Native.RegisterClassExW(ref wc) == 0)
            {
                throw new InvalidOperationException($"cannot register the message window class ({Marshal.GetLastPInvokeError()})");
            }
            _registered = true; // the class name stays allocated for the process
        }
        // WS_EX_TOOLWINDOW, WS_POPUP, never shown.
        Handle = Native.CreateWindowExW(0x80, ClassName, "Freefall", 0x80000000, 0, 0, 0, 0, 0, 0, instance, 0);
        if (Handle == 0)
        {
            throw new InvalidOperationException($"cannot create the message window ({Marshal.GetLastPInvokeError()})");
        }
        Windows[Handle] = this;
    }

    [UnmanagedCallersOnly]
    static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            if (Windows.TryGetValue(hwnd, out var w) && w.Message?.Invoke(msg, wParam, lParam) == true)
            {
                return 0;
            }
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"freefall: message handler failed: {e}");
        }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (Handle != 0)
        {
            Windows.Remove(Handle);
            Native.DestroyWindow(Handle);
            Handle = 0;
        }
    }
}
