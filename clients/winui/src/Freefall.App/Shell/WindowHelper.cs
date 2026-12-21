using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace Freefall.App.Shell;

/// <summary>Window chores shared by every Freefall window.</summary>
internal static class WindowHelper
{
    public static nint Handle(Window w) => WindowNative.GetWindowHandle(w);

    /// <summary>Icon, title, and out of screen capture unless the user wants Freefall seen.</summary>
    public static void Prepare(Window w, string title, bool seeFreefall)
    {
        w.Title = title;
        w.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        Native.ExcludeFromCapture(Handle(w), !seeFreefall);
    }

    /// <summary>Size in device-independent pixels, scaled for the window's monitor.</summary>
    public static void Resize(Window w, int width, int height)
    {
        var scale = Native.GetDpiForWindow(Handle(w)) / 96.0;
        w.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(width * scale), (int)(height * scale)));
    }

    public static void Center(Window w)
    {
        var area = DisplayArea.GetFromWindowId(w.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var size = w.AppWindow.Size;
        w.AppWindow.Move(new Windows.Graphics.PointInt32(area.X + (area.Width - size.Width) / 2, area.Y + (area.Height - size.Height) / 2));
    }

    /// <summary>A popover-like window: no title bar, not resizable, kept on top.</summary>
    public static void MakeFlyout(Window w)
    {
        if (w.AppWindow.Presenter is OverlappedPresenter p)
        {
            p.IsResizable = false;
            p.IsMaximizable = false;
            p.IsMinimizable = false;
            p.IsAlwaysOnTop = true;
            p.SetBorderAndTitleBar(true, false);
        }
        w.AppWindow.IsShownInSwitchers = false;
    }

    /// <summary>Put a flyout next to the pointer's corner of the work area (above the tray on a bottom taskbar).</summary>
    public static void PlaceNearTray(Window w)
    {
        Native.GetCursorPos(out var p);
        var area = Native.WorkArea(p);
        var size = w.AppWindow.Size;
        var margin = (int)(12 * Native.GetDpiForWindow(Handle(w)) / 96.0);
        var x = Math.Clamp(p.X - size.Width / 2, area.Left + margin, area.Right - size.Width - margin);
        // Whichever edge of the work area the pointer is nearer (the taskbar side).
        var y = p.Y > (area.Top + area.Bottom) / 2 ? area.Bottom - size.Height - margin : area.Top + margin;
        w.AppWindow.Move(new Windows.Graphics.PointInt32(x, y));
    }

    public static void Show(Window w)
    {
        w.AppWindow.Show(true);
        w.Activate();
        Native.SetForegroundWindow(Handle(w));
    }

    public static WindowId Id(Window w) => w.AppWindow.Id;
}
