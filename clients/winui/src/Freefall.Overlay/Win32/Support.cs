using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Freefall.Overlay.Marks;
using Freefall.Overlay.Rendering;
using Microsoft.Win32;

namespace Freefall.Overlay.Win32;

/// <summary>A 32 bpp premultiplied DIB section selected into a memory DC, with a GDI+ bitmap over the
/// same pixels: GDI+ draws straight into what UpdateLayeredWindow presents.</summary>
internal sealed unsafe class Surface : IDisposable
{
    readonly nint _bitmap;
    readonly nint _old;
    readonly Bitmap _image;

    public Surface(int width, int height)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        var screen = Native.GetDC(0);
        Dc = Native.CreateCompatibleDC(screen);
        _ = Native.ReleaseDC(0, screen);
        if (Dc == 0)
        {
            throw new Win32Exception("could not create a memory DC for the overlay");
        }
        var header = new Native.BITMAPINFOHEADER
        {
            BiSize = (uint)sizeof(Native.BITMAPINFOHEADER),
            BiWidth = Width,
            BiHeight = -Height, // top-down
            BiPlanes = 1,
            BiBitCount = 32,
        };
        _bitmap = Native.CreateDIBSection(Dc, header, 0, out var bits, 0, 0);
        if (_bitmap == 0 || bits == 0)
        {
            _ = Native.DeleteDC(Dc);
            throw new Win32Exception("could not create the overlay's bitmap");
        }
        _old = Native.SelectObject(Dc, _bitmap);
        _image = new Bitmap(Width, Height, Width * 4, PixelFormat.Format32bppPArgb, bits);
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>The memory DC holding the pixels (for UpdateLayeredWindow).</summary>
    public nint Dc { get; }

    /// <summary>A cleared, antialiased Graphics over the pixels. Dispose it before presenting.</summary>
    public Graphics Begin()
    {
        var g = Graphics.FromImage(_image);
        g.Clear(Color.Transparent);
        Gfx.Prepare(g);
        return g;
    }

    public void Dispose()
    {
        _image.Dispose();
        _ = Native.SelectObject(Dc, _old);
        _ = Native.DeleteObject(_bitmap);
        _ = Native.DeleteDC(Dc);
    }
}

/// <summary>Monitors (bounds, work area and DPI scale in physical pixels) and the pointer.</summary>
internal static unsafe class Displays
{
    [ThreadStatic]
    static List<nint>? _found;

    public static IReadOnlyList<DisplayInfo> All()
    {
        _found = [];
        try
        {
            _ = Native.EnumDisplayMonitors(0, 0, &Collect, 0);
            return [.. _found.Select(Info)];
        }
        finally
        {
            _found = null;
        }
    }

    [UnmanagedCallersOnly]
    static int Collect(nint monitor, nint hdc, Native.RECT* rect, nint data)
    {
        _found?.Add(monitor);
        return 1;
    }

    static DisplayInfo Info(nint monitor)
    {
        var mi = new Native.MONITORINFO { CbSize = (uint)sizeof(Native.MONITORINFO) };
        _ = Native.GetMonitorInfoW(monitor, ref mi);
        var scale = Native.GetDpiForMonitor(monitor, Native.MDT_EFFECTIVE_DPI, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0;
        return new DisplayInfo(monitor, Rect(mi.RcMonitor), Rect(mi.RcWork), scale);
    }

    static RectD Rect(Native.RECT r) => RectD.FromEdges(r.Left, r.Top, r.Right, r.Bottom);

    /// <summary>The real pointer, in physical pixels (the process is per-monitor DPI aware).</summary>
    public static PointD Pointer() => Native.GetCursorPos(out var p) ? new PointD(p.X, p.Y) : default;
}

/// <summary>What Windows says about the user's preferences.</summary>
internal static class SystemPrefs
{
    /// <summary>Apps use the dark theme (Settings > Personalization > Colors).</summary>
    public static bool DarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>Settings > Accessibility > Visual effects > Animation effects is off.</summary>
    public static bool AnimationsOff() =>
        Native.SystemParametersInfoW(Native.SPI_GETCLIENTAREAANIMATION, 0, out var on, 0) && on == 0;
}

/// <summary>Plain text to the clipboard (CF_UNICODETEXT).</summary>
internal static unsafe class ClipboardText
{
    public static bool Set(nint owner, string text)
    {
        var opened = false;
        for (var i = 0; i < 10 && !opened; i++)
        {
            opened = Native.OpenClipboard(owner);
            if (!opened)
            {
                Thread.Sleep(15);
            }
        }
        if (!opened)
        {
            return false;
        }
        try
        {
            _ = Native.EmptyClipboard();
            var bytes = (nuint)((text.Length + 1) * sizeof(char));
            var mem = Native.GlobalAlloc(Native.GMEM_MOVEABLE, bytes);
            if (mem == 0)
            {
                return false;
            }
            var dst = (char*)Native.GlobalLock(mem);
            if (dst == null)
            {
                _ = Native.GlobalFree(mem);
                return false;
            }
            text.AsSpan().CopyTo(new Span<char>(dst, text.Length));
            dst[text.Length] = '\0';
            _ = Native.GlobalUnlock(mem);
            if (Native.SetClipboardData(Native.CF_UNICODETEXT, mem) == 0)
            {
                _ = Native.GlobalFree(mem);
                return false;
            }
            return true;
        }
        finally
        {
            _ = Native.CloseClipboard();
        }
    }
}
