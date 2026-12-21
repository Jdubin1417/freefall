using Freefall.Core.Shortcuts;
using Microsoft.UI.Dispatching;

namespace Freefall.App.Shell;

/// <summary>
/// Global shortcuts: hold to talk, open the command box, and an optional
/// extra stop. Windows hotkeys report only the press; the talk key's release
/// is seen by polling it until it comes up (hold-to-talk, as on the Mac).
/// </summary>
internal sealed class HotkeyManager : IDisposable
{
    public const int TalkId = 1;
    public const int OpenId = 2;
    public const int StopId = 3;

    readonly MessageWindow _window;
    readonly DispatcherQueueTimer _releaseTimer;
    readonly HashSet<int> _registered = [];
    uint _talkKey;
    bool _talking;

    public event Action? TalkDown;
    public event Action? TalkUp;
    public event Action? Open;
    public event Action? Stop;

    public HotkeyManager(MessageWindow window, DispatcherQueue queue)
    {
        _window = window;
        _window.Message += OnMessage;
        _releaseTimer = queue.CreateTimer();
        _releaseTimer.Interval = TimeSpan.FromMilliseconds(30);
        _releaseTimer.Tick += (_, _) => PollRelease();
    }

    /// <summary>Register the three shortcuts. Returns the ones Windows refused (taken by another app).</summary>
    public IReadOnlyList<string> Register(string talk, string open, string stop)
    {
        UnregisterAll();
        var refused = new List<string>();
        var t = Shortcut.Parse(talk);
        var o = Shortcut.Parse(open);
        var s = Shortcut.Parse(stop);
        if (Shortcut.Clash(t, o) || Shortcut.Clash(t, s) || Shortcut.Clash(o, s))
        {
            refused.Add("two shortcuts use the same keys");
        }
        if (t is { } talkKeys && !Add(TalkId, talkKeys))
        {
            refused.Add($"talk ({talkKeys})");
        }
        _talkKey = t?.Key ?? 0;
        if (o is { } openKeys && !Add(OpenId, openKeys))
        {
            refused.Add($"open ({openKeys})");
        }
        if (s is { } stopKeys && !Add(StopId, stopKeys))
        {
            refused.Add($"stop ({stopKeys})");
        }
        return refused;
    }

    bool Add(int id, Shortcut shortcut)
    {
        if (!Native.RegisterHotKey(_window.Handle, id, shortcut.Modifiers | Shortcut.NoRepeat, shortcut.Key))
        {
            return false;
        }
        _registered.Add(id);
        return true;
    }

    void UnregisterAll()
    {
        foreach (var id in _registered)
        {
            Native.UnregisterHotKey(_window.Handle, id);
        }
        _registered.Clear();
    }

    bool OnMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg != Native.WM_HOTKEY)
        {
            return false;
        }
        switch ((int)wParam)
        {
            case TalkId when !_talking:
                _talking = true;
                TalkDown?.Invoke();
                _releaseTimer.Start();
                break;
            case OpenId:
                Open?.Invoke();
                break;
            case StopId:
                Stop?.Invoke();
                break;
        }
        return true;
    }

    void PollRelease()
    {
        // The high bit is set while the key is down.
        if (_talkKey != 0 && (Native.GetAsyncKeyState((int)_talkKey) & 0x8000) != 0)
        {
            return;
        }
        _releaseTimer.Stop();
        _talking = false;
        TalkUp?.Invoke();
    }

    public void Dispose()
    {
        _releaseTimer.Stop();
        UnregisterAll();
        _window.Message -= OnMessage;
    }
}
