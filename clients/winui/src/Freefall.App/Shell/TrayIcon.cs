namespace Freefall.App.Shell;

/// <summary>
/// The notification-area icon: left click opens the command box, right
/// click the menu (the Mac app's menu bar item). Its tooltip says what is
/// shared with whom, or "Not sending anything".
/// </summary>
internal sealed unsafe class TrayIcon : IDisposable
{
    const uint CallbackMessage = Native.WM_APP + 1;
    readonly MessageWindow _window;
    readonly uint _taskbarCreated;
    nint _icon;
    bool _added;
    string _tip = "Freefall";

    public event Action? Clicked;

    /// <summary>The menu to show: (label, enabled, action); a null label is a separator.</summary>
    public Func<IReadOnlyList<(string? Label, bool Enabled, Action? Action)>>? MenuItems { get; set; }

    public TrayIcon(MessageWindow window, string iconPath)
    {
        _window = window;
        _taskbarCreated = Native.RegisterWindowMessageW("TaskbarCreated");
        var size = Native.GetSystemMetrics(Native.SM_CXSMICON);
        _icon = Native.LoadImageW(0, iconPath, Native.IMAGE_ICON, size, size, Native.LR_LOADFROMFILE);
        window.Message += OnMessage;
        Add();
    }

    void Add()
    {
        var data = Data(Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP | Native.NIF_SHOWTIP);
        _added = Native.Shell_NotifyIcon(Native.NIM_ADD, ref data);
        data.uVersion = Native.NOTIFYICON_VERSION_4;
        Native.Shell_NotifyIcon(Native.NIM_SETVERSION, ref data);
    }

    Native.NOTIFYICONDATAW Data(uint flags)
    {
        var data = new Native.NOTIFYICONDATAW
        {
            cbSize = sizeof(Native.NOTIFYICONDATAW),
            hWnd = _window.Handle,
            uID = 1,
            uFlags = flags,
            uCallbackMessage = CallbackMessage,
            hIcon = _icon,
        };
        Native.Copy(_tip, data.szTip, 128);
        return data;
    }

    public void SetTooltip(string tip)
    {
        _tip = tip.Length > 127 ? tip[..127] : tip;
        if (_added)
        {
            var data = Data(Native.NIF_TIP | Native.NIF_SHOWTIP);
            Native.Shell_NotifyIcon(Native.NIM_MODIFY, ref data);
        }
    }

    /// <summary>A Windows notification from the icon (an update, a stop).</summary>
    public void Notify(string title, string text)
    {
        if (!_added)
        {
            return;
        }
        var data = Data(Native.NIF_INFO);
        Native.Copy(text, data.szInfo, 256);
        Native.Copy(title, data.szInfoTitle, 64);
        Native.Shell_NotifyIcon(Native.NIM_MODIFY, ref data);
    }

    bool OnMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg == _taskbarCreated)
        {
            Add(); // Explorer restarted
            return true;
        }
        if (msg != CallbackMessage)
        {
            return false;
        }
        // NOTIFYICON_VERSION_4: the event is in the low word of lParam.
        switch ((int)(lParam & 0xFFFF))
        {
            case Native.NIN_SELECT or Native.NIN_KEYSELECT or Native.WM_LBUTTONUP:
                Clicked?.Invoke();
                return true;
            case Native.WM_CONTEXTMENU or Native.WM_RBUTTONUP:
                ShowMenu();
                return true;
        }
        return false;
    }

    void ShowMenu()
    {
        var items = MenuItems?.Invoke() ?? [];
        var menu = Native.CreatePopupMenu();
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var (label, enabled, _) = items[i];
                if (label is null)
                {
                    Native.AppendMenuW(menu, Native.MF_SEPARATOR, 0, null);
                }
                else
                {
                    Native.AppendMenuW(menu, Native.MF_STRING | (enabled ? 0 : Native.MF_GRAYED), (nuint)(i + 1), label);
                }
            }
            Native.GetCursorPos(out var p);
            // The menu closes when the user clicks elsewhere only if our window is in front.
            Native.SetForegroundWindow(_window.Handle);
            var chosen = Native.TrackPopupMenuEx(menu, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON | Native.TPM_BOTTOMALIGN, p.X, p.Y, _window.Handle, 0);
            Native.PostMessageW(_window.Handle, 0, 0, 0);
            if (chosen > 0 && chosen <= items.Count)
            {
                items[chosen - 1].Action?.Invoke();
            }
        }
        finally
        {
            Native.DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        _window.Message -= OnMessage;
        if (_added)
        {
            var data = Data(0);
            Native.Shell_NotifyIcon(Native.NIM_DELETE, ref data);
            _added = false;
        }
        if (_icon != 0)
        {
            Native.DestroyIcon(_icon);
            _icon = 0;
        }
    }
}
