using System.Globalization;
using Freefall.Core.Brain;
using Freefall.Core.Interop;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Freefall.App.Views;

/// <summary>Settings > Privacy: what is shared (the whole screen or one app), whether Freefall
/// is in the frames, memory, notes for one app, and the recipients the user accepted.</summary>
public sealed partial class SettingsWindow
{
    const string OwnApp = "Freefall";

    readonly ComboBox _appBox = new() { MinWidth = 260 };
    readonly StackPanel _memoryPanel = new() { Spacing = 4 };
    readonly Button _clearMemory = new() { Content = "Clear memory" };
    readonly TextBlock _consentText = Ui.Hint("");
    readonly StackPanel _consentPanel = new() { Spacing = 2 };
    readonly Button _forget = new() { Content = "Forget" };
    readonly StackPanel _notesPanel = new() { Spacing = 8 };
    readonly ComboBox _noteApp = new() { MinWidth = 170, PlaceholderText = "Choose a running app" };
    readonly TextBox _noteText = new() { PlaceholderText = "One line, up to 200 characters", MaxLength = 200 };
    readonly Button _addNote = new() { Content = "Add note" };
    readonly Button _clearNotes = new() { Content = "Clear all notes" };
    readonly ProgressRing _notesBusy = new() { Width = 16, Height = 16, IsActive = false, Visibility = Visibility.Collapsed };
    readonly TextBlock _notesError = new() { FontSize = 12, TextWrapping = TextWrapping.WrapWholeWords };
    readonly List<Button> _noteButtons = [];
    AppNotes? _notes;
    bool _notesWorking;
    bool _hasNotes;
    bool _appsLoaded;

    void BuildPrivacy()
    {
        var p = PrivacyPage;
        p.Children.Add(Section("What is shared"));
        var whatText = Ui.Hint("");
        _loaders.Add(s => whatText.Text = s.CaptureMode == "app"
            ? "Only that app's windows are sent; everything else is blacked out, and Freefall reads and acts in that app only."
            : "Every window on the display you use is sent to the model while Freefall works, with the text you type or say and the text of the app you work in. Windows draws a yellow border around what is shared.");
        p.Children.Add(Card("Share", whatText,
            Choice([("screen", "Whole screen"), ("app", "One app (Private mode)")], s => s.CaptureMode, (s, v) => s.CaptureMode = v, 220)));

        var refresh = IconButton("\uE72C", "Refresh the list of apps");
        refresh.Click += (_, _) => LoadApps();
        AutomationProperties.SetName(_appBox, "App to share");
        var noApp = new InfoBar
        {
            Severity = InfoBarSeverity.Warning,
            IsClosable = false,
            Title = "Pick an app",
            Message = "Until you pick one, the whole screen is shared and Background runs as Dry-run.",
        };
        Border? appCard = null;
        _loaders.Add(s =>
        {
            appCard!.Visibility = s.CaptureMode == "app" ? Visibility.Visible : Visibility.Collapsed;
            Ui.Open(noApp, string.IsNullOrWhiteSpace(s.PrivateApp));
            if (_appsLoaded)
            {
                SelectApp(s.PrivateApp);
            }
        });
        _appBox.SelectionChanged += (_, _) =>
        {
            if (!_loading && Ui.Selected(_appBox) is { } app && app != _host.Settings.Current.PrivateApp)
            {
                Save(s => s.PrivateApp = app);
            }
        };
        appCard = Card("App to share", "The apps with a window open now. Background mode acts in this app while you keep working.",
            Row(_appBox, refresh), noApp);
        p.Children.Add(appCard);

        p.Children.Add(Section("What the model sees"));
        p.Children.Add(Card("Show Freefall in captures", "Off: Freefall's windows, the companion and its drawings' controls are left out of what is captured.",
            Toggle(s => s.SeeFreefall, (s, v) => s.SeeFreefall = v)));

        p.Children.Add(Section("Memory"));
        _clearMemory.Click += OnClearMemory;
        p.Children.Add(Card("Remember my recent tasks and preferences",
            @"Kept only on this PC, in %USERPROFILE%\.freefall\memory.json. A short summary goes to the model you picked with each request, so it plans with your context.",
            Toggle(s => s.MemoryOn, (s, v) => s.MemoryOn = v), _memoryPanel, _clearMemory));

        p.Children.Add(Section("Notes for one app"));
        AutomationProperties.SetName(_noteApp, "App for the note");
        AutomationProperties.SetName(_noteText, "Note");
        _addNote.Click += OnAddNote;
        _clearNotes.Click += OnClearNotes;
        var add = new Grid { ColumnSpacing = 8 };
        add.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        add.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        add.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        add.Children.Add(_noteApp);
        Grid.SetColumn(_noteText, 1);
        add.Children.Add(_noteText);
        Grid.SetColumn(_addNote, 2);
        add.Children.Add(_addNote);
        _notesError.Foreground = Ui.Res("FreefallErrorBrush");
        _notesError.Visibility = Visibility.Collapsed;
        _notesPanel.Children.Add(Ui.Hint("Reading notes from the brain…"));
        p.Children.Add(Card("Notes for one app",
            "Instructions the model follows in one app only, such as how to sign emails in your mail app. Notes go only with tasks in that app and never turn off confirmations.",
            null, _notesPanel, add, _notesError, Row(_clearNotes, _notesBusy)));

        p.Children.Add(Section("Recipients you accepted"));
        _forget.Click += OnForget;
        p.Children.Add(Card("Recipients you accepted", _consentText, _forget, _consentPanel));
    }

    // ---------------------------------------------------------------- apps

    void LoadApps()
    {
        IReadOnlyList<AppWindowInfo> apps;
        try
        {
            apps = _host.Native.ListApps();
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            apps = [];
            ShowProblem("Apps could not be listed", e.Message);
        }
        var culture = StringComparer.Create(CultureInfo.CurrentCulture, ignoreCase: true);
        var choices = new List<(string, string)> { ("", "Pick an app") };
        foreach (var g in apps.Where(a => a.Name.Trim().Length > 0 && !string.Equals(a.Name, OwnApp, StringComparison.OrdinalIgnoreCase))
                     .GroupBy(a => a.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, culture))
        {
            var title = g.Select(a => a.Title.Trim()).FirstOrDefault(t => t.Length > 0 && !string.Equals(t, g.Key, StringComparison.OrdinalIgnoreCase));
            choices.Add((g.Key, title is null ? g.Key : $"{g.Key} — {(title.Length > 48 ? title[..47] + "…" : title)}"));
        }
        _loading = true;
        try
        {
            Ui.Fill(_appBox, choices);
            _appsLoaded = true;
            SelectApp(_host.Settings.Current.PrivateApp);
            var picked = Ui.Selected(_noteApp);
            Ui.Fill(_noteApp, AppNotes.Choices(apps.Select(a => a.Name), OwnApp).Select(n => (n, n)));
            if (picked is not null && _noteApp.Items.OfType<ComboBoxItem>().Any(i => (string?)i.Tag == picked))
            {
                Ui.Select(_noteApp, picked);
            }
        }
        finally
        {
            _loading = false;
        }
    }

    void SelectApp(string app)
    {
        if (app.Length > 0 && !_appBox.Items.OfType<ComboBoxItem>().Any(i => string.Equals(i.Tag as string, app, StringComparison.Ordinal)))
        {
            _appBox.Items.Add(new ComboBoxItem { Content = $"{app} (not running)", Tag = app });
        }
        Ui.Select(_appBox, app);
    }

    // ---------------------------------------------------------------- memory

    void RefreshMemory()
    {
        _memoryPanel.Children.Clear();
        var m = _host.Memory.Current;
        if (m.IsEmpty)
        {
            _memoryPanel.Children.Add(Ui.Hint("Nothing remembered yet."));
        }
        foreach (var e in m.Preferences)
        {
            _memoryPanel.Children.Add(MemoryLine("Preference", e.Text));
        }
        foreach (var e in m.Tasks)
        {
            _memoryPanel.Children.Add(MemoryLine("Task", e.Text));
        }
        _clearMemory.IsEnabled = !m.IsEmpty;
    }

    static Grid MemoryLine(string kind, string text)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(Ui.Hint(kind));
        var value = new TextBlock { Text = text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = true };
        ToolTipService.SetToolTip(value, text);
        Grid.SetColumn(value, 1);
        row.Children.Add(value);
        return row;
    }

    void OnClearMemory(object sender, RoutedEventArgs e)
    {
        try
        {
            _host.Memory.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowProblem("Memory was not cleared", ex.Message);
        }
        RefreshMemory();
    }

    // ---------------------------------------------------------------- consent

    void RefreshConsent()
    {
        var accepted = _host.Consent.Accepted();
        _consentPanel.Children.Clear();
        _forget.IsEnabled = accepted is not null;
        if (accepted is null)
        {
            _consentText.Text = "None yet. Before the first session Freefall shows who would receive your screen and text, and asks.";
            return;
        }
        _consentText.Text = "Freefall asks again when a new company would receive data. Forget makes it ask again before the next session; the command-line client shares this list.";
        if (accepted.Count == 0)
        {
            _consentPanel.Children.Add(new TextBlock { Text = "• Only the brain on this PC" });
        }
        foreach (var name in accepted.Order(StringComparer.CurrentCultureIgnoreCase))
        {
            _consentPanel.Children.Add(new TextBlock { Text = "• " + name });
        }
    }

    async void OnForget(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!await Ui.ConfirmAsync(Content.XamlRoot, "Forget the recipients you accepted?",
                    "Freefall asks again, and shows who receives what, before the next session. The command-line client shares this list, so it asks again too.",
                    "Forget"))
            {
                return;
            }
            _host.Consent.Forget();
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                ShowProblem("Nothing was forgotten", ex.Message);
            }
        }
        if (!_closed)
        {
            RefreshConsent();
        }
    }

    // ---------------------------------------------------------------- notes

    Task ListNotesAsync() => RunNotesAsync((n, ct) => n.ListAsync(ct));

    /// <summary>Runs one notes command through the brain (it can take seconds), with the controls off meanwhile.</summary>
    async Task RunNotesAsync(Func<AppNotes, CancellationToken, Task<AppNotesAnswer>> command, Action? whenDone = null)
    {
        if (_notesWorking || _closed)
        {
            return;
        }
        _notes ??= new AppNotes(_host.Settings, _host.AppDir);
        var notes = _notes;
        var ct = _life.Token;
        SetNotesWorking(true);
        NotesError("");
        try
        {
            var answer = await Task.Run(() => command(notes, ct), ct);
            if (_closed)
            {
                return;
            }
            if (answer.Ok)
            {
                ShowNotes(answer);
                whenDone?.Invoke();
            }
            else
            {
                if (answer.Apps.Count > 0)
                {
                    ShowNotes(answer);
                }
                else if (!_hasNotes)
                {
                    _notesPanel.Children.Clear();
                }
                NotesError(answer.Error ?? AppNotes.Unreadable);
            }
        }
        catch (OperationCanceledException)
        {
            // The window closed.
        }
        catch (Exception e)
        {
            if (!_closed)
            {
                NotesError("App notes could not be read or changed: " + e.Message);
            }
        }
        finally
        {
            if (!_closed)
            {
                SetNotesWorking(false);
            }
        }
    }

    void ShowNotes(AppNotesAnswer answer)
    {
        _notesPanel.Children.Clear();
        _noteButtons.Clear();
        if (!answer.Enabled)
        {
            _notesPanel.Children.Add(Ui.Hint("Notes are off in the brain's config (app_notes = false), so none are sent."));
        }
        if (answer.Apps.Count == 0)
        {
            _notesPanel.Children.Add(Ui.Hint("No notes yet."));
        }
        foreach (var app in answer.AppNames)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var lines = new StackPanel { Spacing = 2 };
            lines.Children.Add(new TextBlock { Text = app, FontWeight = FontWeights.SemiBold });
            foreach (var note in answer.Apps[app])
            {
                lines.Children.Add(new TextBlock { Text = note, FontSize = 12, TextWrapping = TextWrapping.WrapWholeWords, IsTextSelectionEnabled = true });
            }
            row.Children.Add(lines);
            var remove = new Button { Content = "Remove", VerticalAlignment = VerticalAlignment.Top };
            AutomationProperties.SetName(remove, $"Remove the notes for {app}");
            remove.Click += async (_, _) =>
            {
                try
                {
                    if (await Ui.ConfirmAsync(Content.XamlRoot, $"Remove all notes for {app}?",
                            "Every note for this app is deleted. This cannot be undone.", "Remove notes"))
                    {
                        await RunNotesAsync((n, ct) => n.RemoveAsync(app, ct));
                    }
                }
                catch (Exception ex)
                {
                    if (!_closed)
                    {
                        NotesError(ex.Message);
                    }
                }
            };
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            _noteButtons.Add(remove);
            _notesPanel.Children.Add(row);
        }
        _hasNotes = answer.Apps.Count > 0;
        SetNotesWorking(_notesWorking);
    }

    void NotesError(string text)
    {
        _notesError.Text = text;
        _notesError.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void SetNotesWorking(bool working)
    {
        _notesWorking = working;
        _notesBusy.IsActive = working;
        _notesBusy.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
        _addNote.IsEnabled = !working;
        _noteApp.IsEnabled = !working;
        _noteText.IsEnabled = !working;
        _clearNotes.IsEnabled = !working && _hasNotes;
        foreach (var b in _noteButtons)
        {
            b.IsEnabled = !working;
        }
    }

    async void OnAddNote(object sender, RoutedEventArgs e)
    {
        var app = Ui.Selected(_noteApp);
        var text = _noteText.Text.Trim();
        if (string.IsNullOrWhiteSpace(app) || text.Length == 0)
        {
            NotesError("Choose an app and write the note first.");
            return;
        }
        try
        {
            await RunNotesAsync((n, ct) => n.AddAsync(app, text, ct), () => _noteText.Text = "");
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                NotesError(ex.Message);
            }
        }
    }

    async void OnClearNotes(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await Ui.ConfirmAsync(Content.XamlRoot, "Clear all app notes?",
                    "Every note for every app is deleted. This cannot be undone.", "Clear all notes"))
            {
                await RunNotesAsync((n, ct) => n.ClearAsync(ct));
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                NotesError(ex.Message);
            }
        }
    }
}
