using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Freefall.Overlay.Win32;

/// <summary>A window of the overlay's own class. Messages arrive on the thread that created it (the
/// app's UI thread, whose message loop dispatches them).</summary>
internal abstract unsafe class Win32Window : IDisposable
{
    // Messages arrive on the thread that created the window, so each thread keeps its own map.
    [ThreadStatic]
    static Dictionary<nint, Win32Window>? _live;
    static readonly object ClassGate = new();
    static ushort _atom;
    static nint _instance;

    protected Win32Window(uint exStyle, uint style, nint parent)
    {
        EnsureClass();
        Handle = Native.CreateWindowExW(exStyle, _atom, 0, style, 0, 0, 1, 1, parent, 0, _instance, 0);
        if (Handle == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "could not create an overlay window");
        }
        Live[Handle] = this;
    }

    static Dictionary<nint, Win32Window> Live => _live ??= [];

    public nint Handle { get; private set; }

    static void EnsureClass()
    {
        lock (ClassGate)
        {
            if (_atom != 0)
            {
                return;
            }
            _instance = Native.GetModuleHandleW(null);
            // Process-lifetime class name: never freed, the class stays registered.
            var name = Marshal.StringToHGlobalUni("FreefallOverlay." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var wc = new Native.WNDCLASSEXW
            {
                CbSize = (uint)sizeof(Native.WNDCLASSEXW),
                LpfnWndProc = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WndProc,
                HInstance = _instance,
                HCursor = Native.LoadCursorW(0, Native.IDC_ARROW),
                LpszClassName = name,
            };
            var atom = Native.RegisterClassExW(wc);
            if (atom == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "could not register the overlay window class");
            }
            _atom = atom;
        }
    }

    [UnmanagedCallersOnly]
    static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (Live.TryGetValue(hwnd, out var win))
        {
            try
            {
                if (win.OnMessage(msg, wParam, lParam) is nint handled)
                {
                    return handled;
                }
            }
#pragma warning disable CA1031 // An exception must never unwind into the native message loop.
            catch (Exception e)
#pragma warning restore CA1031
            {
                Trace.WriteLine("freefall overlay: " + e);
            }
        }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    /// <summary>Handle a message; null lets DefWindowProc have it.</summary>
    protected abstract nint? OnMessage(uint msg, nint wParam, nint lParam);

    public void Dispose()
    {
        if (Handle == 0)
        {
            return;
        }
        Live.Remove(Handle);
        _ = Native.DestroyWindow(Handle);
        Handle = 0;
    }
}

/// <summary>A hidden message-only window: the 60 Hz animation timer and work posted back to the UI thread.</summary>
internal sealed class MessageWindow : Win32Window
{
    const uint WM_RUN = Native.WM_APP + 1;
    const nuint TimerId = 1;
    readonly ConcurrentQueue<Action> _queue = new();
    volatile bool _closed;
    bool _timer;

    public MessageWindow() : base(0, 0, Native.HWND_MESSAGE)
    {
    }

    public event Action? Tick;

    public void StartTimer(uint milliseconds)
    {
        if (!_timer && Handle != 0)
        {
            _timer = Native.SetTimer(Handle, TimerId, milliseconds, 0) != 0;
        }
    }

    public void StopTimer()
    {
        if (_timer)
        {
            _ = Native.KillTimer(Handle, TimerId);
            _timer = false;
        }
    }

    /// <summary>Run <paramref name="action"/> on the UI thread (callable from any thread). Dropped once closed.</summary>
    public void Post(Action action)
    {
        if (_closed)
        {
            return;
        }
        _queue.Enqueue(action);
        var hwnd = Handle;
        if (hwnd != 0)
        {
            _ = Native.PostMessageW(hwnd, WM_RUN, 0, 0);
        }
    }

    protected override nint? OnMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case Native.WM_TIMER when wParam == (nint)TimerId:
                Tick?.Invoke();
                return 0;
            case WM_RUN:
                while (!_closed && _queue.TryDequeue(out var action))
                {
                    action();
                }
                return 0;
            default:
                return null;
        }
    }

    public void Close()
    {
        StopTimer();
        _closed = true;
        _queue.Clear();
        Dispose();
    }
}

/// <summary>A click-through, topmost, never-activating layered window presented with UpdateLayeredWindow.</summary>
internal sealed unsafe class LayeredWindow : Win32Window
{
    const uint ExStyle = Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST | Native.WS_EX_TRANSPARENT;
    bool _clickThrough = true;
    bool _shown;
    uint? _affinity;

    public LayeredWindow() : base(ExStyle, Native.WS_POPUP, 0)
    {
    }

    /// <summary>A left button went down or up at (x, y) client pixels (never from injected input).</summary>
    public event Action<int, int, bool>? Button;

    /// <summary>The wheel turned (delta, screen x, screen y).</summary>
    public event Action<int, int, int>? Wheel;

    /// <summary>Asked for the cursor: true shows the hand.</summary>
    public Func<bool>? WantsHand { get; set; }

    /// <summary>Displays or settings changed.</summary>
    public event Action? EnvironmentChanged;

    public bool Shown => _shown;

    /// <summary>Clicks pass through (WS_EX_TRANSPARENT) unless the pointer is over something interactive.</summary>
    public bool ClickThrough
    {
        get => _clickThrough;
        set
        {
            if (value == _clickThrough || Handle == 0)
            {
                return;
            }
            var ex = Native.GetWindowLongPtrW(Handle, Native.GWL_EXSTYLE);
            ex = value ? ex | (nint)Native.WS_EX_TRANSPARENT : ex & ~(nint)Native.WS_EX_TRANSPARENT;
            _ = Native.SetWindowLongPtrW(Handle, Native.GWL_EXSTYLE, ex);
            _clickThrough = value;
        }
    }

    /// <summary>Keep the window out of screen capture (WDA_EXCLUDEFROMCAPTURE) or let it in.</summary>
    public void SetCaptureExcluded(bool excluded)
    {
        var want = excluded ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE;
        if (_affinity == want || Handle == 0)
        {
            return;
        }
        if (Native.SetWindowDisplayAffinity(Handle, want))
        {
            _affinity = want;
        }
        else
        {
            Trace.WriteLine($"freefall overlay: SetWindowDisplayAffinity failed ({Marshal.GetLastPInvokeError()})");
        }
    }

    /// <summary>Show <paramref name="surface"/> with its top-left at (x, y) screen pixels.</summary>
    public void Present(Surface surface, int x, int y)
    {
        if (Handle == 0)
        {
            return;
        }
        var dst = new Native.POINT { X = x, Y = y };
        var size = new Native.SIZE { Cx = surface.Width, Cy = surface.Height };
        var src = new Native.POINT();
        var blend = new Native.BLENDFUNCTION
        {
            BlendOp = Native.AC_SRC_OVER,
            SourceConstantAlpha = 255,
            AlphaFormat = Native.AC_SRC_ALPHA,
        };
        if (!Native.UpdateLayeredWindow(Handle, 0, &dst, &size, surface.Dc, &src, 0, &blend, Native.ULW_ALPHA))
        {
            Trace.WriteLine($"freefall overlay: UpdateLayeredWindow failed ({Marshal.GetLastPInvokeError()})");
            return;
        }
        if (!_shown)
        {
            _ = Native.ShowWindow(Handle, Native.SW_SHOWNOACTIVATE);
            _shown = true;
        }
    }

    public void Hide()
    {
        if (_shown && Handle != 0)
        {
            _ = Native.ShowWindow(Handle, Native.SW_HIDE);
        }
        _shown = false;
    }

    /// <summary>Back above other topmost windows, without activating.</summary>
    public void KeepOnTop()
    {
        if (_shown && Handle != 0)
        {
            _ = Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }
    }

    /// <summary>The input being handled came from SendInput (the agent), not the user's hand.</summary>
    static bool Injected() => Native.GetCurrentInputMessageSource(out var src) && src.OriginId == Native.IMO_INJECTED;

    protected override nint? OnMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case Native.WM_MOUSEACTIVATE:
                return Native.MA_NOACTIVATE;
            case Native.WM_LBUTTONDOWN or Native.WM_LBUTTONUP:
                if (!Injected())
                {
                    Button?.Invoke(Native.LoWord(lParam), Native.HiWord(lParam), msg == Native.WM_LBUTTONDOWN);
                }
                return 0;
            case Native.WM_MOUSEWHEEL:
                if (!Injected())
                {
                    Wheel?.Invoke(Native.HiWord(wParam), Native.LoWord(lParam), Native.HiWord(lParam));
                }
                return 0;
            case Native.WM_SETCURSOR when WantsHand?.Invoke() == true:
                _ = Native.SetCursor(Native.LoadCursorW(0, Native.IDC_HAND));
                return 1;
            case Native.WM_DPICHANGED:
                // The overlay sizes itself for each display; never take the suggested rect.
                EnvironmentChanged?.Invoke();
                return 0;
            case Native.WM_DISPLAYCHANGE or Native.WM_SETTINGCHANGE:
                EnvironmentChanged?.Invoke();
                return null;
            default:
                return null;
        }
    }
}
