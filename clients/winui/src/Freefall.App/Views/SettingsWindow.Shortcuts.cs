using Freefall.Core.Settings;
using Freefall.Core.Shortcuts;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace Freefall.App.Views;

/// <summary>Settings > Shortcuts: talk, open and an extra stop, each recorded from a key press.
/// Esc twice always stops everything and is not a setting.</summary>
public sealed partial class SettingsWindow
{
    sealed record Slot(string Name, Func<AppSettings, string> Get, Action<AppSettings, string> Set, string Default, bool Clearable);

    readonly Slot[] _slots =
    [
        new("talk", s => s.TalkShortcut, (s, v) => s.TalkShortcut = v, "Ctrl+Space", Clearable: false),
        new("open", s => s.OpenShortcut, (s, v) => s.OpenShortcut = v, "Ctrl+Alt+Space", Clearable: true),
        new("extra stop", s => s.StopShortcut, (s, v) => s.StopShortcut = v, "", Clearable: true),
    ];

    readonly Dictionary<Slot, Button> _recorders = [];
    readonly InfoBar _shortcutBar = new() { IsClosable = true };
    Slot? _recording;
    string? _shortcutNote;

    void BuildShortcuts()
    {
        var p = ShortcutsPage;
        p.Children.Add(_shortcutBar);
        p.Children.Add(Section("Keys"));
        p.Children.Add(ShortcutCard(_slots[0], "Talk (hold)", "Hold to talk, in any app; let go to send."));
        p.Children.Add(ShortcutCard(_slots[1], "Open the command box", "Opens Freefall from any app."));
        p.Children.Add(ShortcutCard(_slots[2], "Extra stop", "Another way to stop everything, besides Esc twice. Optional."));
        p.Children.Add(Card("Stop everything", "Esc twice always stops everything and cannot be changed.", Row(Keycap("Esc"), Keycap("Esc"))));
        p.Children.Add(Ui.Hint(
            "Click a shortcut, then press the new keys: Ctrl, Alt, Shift or Win with one more key. Esc is never part of a shortcut. " +
            "Keys Windows or another app already holds are refused; pick others."));
        _loaders.Add(_ => RefreshShortcuts());
        Root.PreviewKeyDown += OnRecorderKey;
    }

    Border ShortcutCard(Slot slot, string title, string hint)
    {
        var record = new Button { MinWidth = 150, FontFamily = Mono };
        AutomationProperties.SetName(record, $"{title}: click, then press the new keys");
        _recorders[slot] = record;
        record.Click += (_, _) =>
        {
            if (_recording == slot)
            {
                CancelRecording();
            }
            else
            {
                _recording = slot;
                _shortcutNote = $"Press the new keys for {title.ToLowerInvariant()}. Esc cancels.";
                RefreshShortcuts();
            }
        };
        var items = new List<FrameworkElement>();
        if (slot.Default.Length > 0)
        {
            var restore = new HyperlinkButton { Content = $"Restore {slot.Default}" };
            _loaders.Add(s => restore.Visibility = slot.Get(s) == slot.Default ? Visibility.Collapsed : Visibility.Visible);
            restore.Click += (_, _) =>
            {
                CancelRecording();
                Save(s => slot.Set(s, slot.Default));
            };
            items.Add(restore);
        }
        items.Add(record);
        if (slot.Clearable)
        {
            var clear = IconButton("\uE711", $"Turn off the {title.ToLowerInvariant()} shortcut");
            _loaders.Add(s => clear.IsEnabled = slot.Get(s).Length > 0);
            clear.Click += (_, _) =>
            {
                CancelRecording();
                Save(s => slot.Set(s, ""));
            };
            items.Add(clear);
        }
        return Card(title, hint, Row([.. items]));
    }

    void RefreshShortcuts()
    {
        var s = _host.Settings.Current;
        foreach (var (slot, button) in _recorders)
        {
            var current = slot.Get(s);
            button.Content = _recording == slot ? "Press the keys…" : current.Length > 0 ? current : "Not set";
        }
        if (_shortcutNote is { } note)
        {
            _shortcutBar.Severity = InfoBarSeverity.Informational;
            _shortcutBar.Title = "";
            _shortcutBar.Message = note;
            Ui.Open(_shortcutBar, true);
        }
        else if (_host.RefusedShortcuts.Count > 0)
        {
            _shortcutBar.Severity = InfoBarSeverity.Warning;
            _shortcutBar.Title = "Windows refused some shortcuts";
            _shortcutBar.Message = $"Another app holds these keys: {string.Join("; ", _host.RefusedShortcuts)}. Pick others.";
            Ui.Open(_shortcutBar, true);
        }
        else
        {
            Ui.Open(_shortcutBar, false);
        }
    }

    void CancelRecording()
    {
        if (_recording is null)
        {
            return;
        }
        _recording = null;
        _shortcutNote = null;
        RefreshShortcuts();
    }

    /// <summary>While a shortcut is recorded, every key press goes to the recorder (not to the focused button).</summary>
    void OnRecorderKey(object sender, KeyRoutedEventArgs e)
    {
        if (_recording is not { } slot)
        {
            return;
        }
        e.Handled = true;
        var key = e.Key;
        var mods = HeldModifiers();
        if (key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl or VirtualKey.Shift or VirtualKey.LeftShift
            or VirtualKey.RightShift or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu or VirtualKey.LeftWindows or VirtualKey.RightWindows)
        {
            if (_recorders.TryGetValue(slot, out var button) && mods != 0)
            {
                button.Content = ModifierText(mods) + "+…";
            }
            return;
        }
        if (key == VirtualKey.Escape)
        {
            _recording = null;
            _shortcutNote = "Esc is never a shortcut: Esc twice always stops everything. Nothing changed.";
            RefreshShortcuts();
            return;
        }
        if (Shortcut.FromKey(mods, (uint)key) is not { } shortcut)
        {
            _shortcutNote = mods == 0
                ? "Hold Ctrl, Alt, Shift or Win with the key. Esc cancels."
                : "That key cannot be part of a shortcut: try a letter, a number, a function key or Space. Esc cancels.";
            RefreshShortcuts();
            return;
        }
        var s = _host.Settings.Current;
        var text = shortcut.ToString();
        if (_slots.FirstOrDefault(o => o != slot && Shortcut.Clash(shortcut, Shortcut.Parse(o.Get(s)))) is { } taken)
        {
            _shortcutNote = $"{text} is already the {taken.Name} shortcut. Press other keys, or Esc to cancel.";
            RefreshShortcuts();
            return;
        }
        _recording = null;
        _shortcutNote = null;
        if (text != slot.Get(s))
        {
            Save(x => slot.Set(x, text));
        }
        RefreshShortcuts();
    }

    /// <summary>"Ctrl+Alt": the held modifiers, in the order <see cref="Shortcut"/> prints them.</summary>
    static string ModifierText(uint mods) => string.Join("+", new[]
    {
        (Shortcut.Control, "Ctrl"), (Shortcut.Alt, "Alt"), (Shortcut.Shift, "Shift"), (Shortcut.Win, "Win"),
    }.Where(m => (mods & m.Item1) != 0).Select(m => m.Item2));

    static uint HeldModifiers()
    {
        static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);
        uint mods = 0;
        if (Down(VirtualKey.Control))
        {
            mods |= Shortcut.Control;
        }
        if (Down(VirtualKey.Menu))
        {
            mods |= Shortcut.Alt;
        }
        if (Down(VirtualKey.Shift))
        {
            mods |= Shortcut.Shift;
        }
        if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows))
        {
            mods |= Shortcut.Win;
        }
        return mods;
    }
}
