using System.Diagnostics;
using Freefall.App.Shell;
using Freefall.Core.Brain;
using Freefall.Core.Diagnostics;
using Freefall.Core.Providers;
using Freefall.Core.Session;
using Freefall.Core.Settings;
using Freefall.Core.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Freefall.App.Views;

/// <summary>
/// Settings (the Mac app's settings window): General, Voice, Models, Safety,
/// Shortcuts, Privacy and About. Every control reads <see cref="SettingsStore.Current"/>
/// and writes through <see cref="SettingsStore.Update"/>; the app applies a change
/// itself (a new session, a restarted brain, shortcuts registered again). Keys go to
/// Windows Credential Manager after a check and are never shown again.
/// </summary>
public sealed partial class SettingsWindow : Window
{
    static readonly FontFamily Mono = new("Consolas");

    readonly AppHost _host;
    readonly CancellationTokenSource _life = new();
    readonly List<Action<AppSettings>> _loaders = [];
    readonly Dictionary<string, StackPanel> _pages;
    readonly HashSet<string> _shown = [];
    readonly TextBlock _brainStatus = Ui.Hint("");
    readonly Button _retry = new() { Content = "Retry", Visibility = Visibility.Collapsed };
    readonly StackPanel _brainNotes = new() { Spacing = 2 };
    bool _loading;
    bool _closed;

    internal SettingsWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();
        WindowHelper.Prepare(this, "Freefall Settings", host.Settings.Current.SeeFreefall);
        WindowHelper.Resize(this, 760, 560);
        WindowHelper.Center(this);
        _pages = new(StringComparer.OrdinalIgnoreCase)
        {
            ["general"] = GeneralPage,
            ["voice"] = VoicePage,
            ["models"] = ModelsPage,
            ["safety"] = SafetyPage,
            ["shortcuts"] = ShortcutsPage,
            ["privacy"] = PrivacyPage,
            ["about"] = AboutPage,
        };
        BuildGeneral();
        BuildVoice();
        BuildModels();
        BuildSafety();
        BuildShortcuts();
        BuildPrivacy();
        BuildAbout();
        Reload();
        RefreshBrain();
        host.Settings.Changed += OnSettingsChanged;
        host.Session.StateChanged += RefreshBrain;
        Activated += OnActivated;
        Root.KeyDown += (_, e) =>
        {
            // The shortcut recorder takes Esc first (PreviewKeyDown) while it listens.
            if (e.Key == Windows.System.VirtualKey.Escape && !e.Handled && _recording is null)
            {
                e.Handled = true;
                Close();
            }
        };
        Closed += (_, _) =>
        {
            _closed = true;
            host.Settings.Changed -= OnSettingsChanged;
            host.Session.StateChanged -= RefreshBrain;
            _rateTimer?.Stop();
            _life.Cancel();
            _life.Dispose();
            _checker.Dispose();
            _serverModels?.Dispose();
        };
    }

    /// <summary>Every change is saved as it is made: Done just closes the window.</summary>
    void OnDone(object sender, RoutedEventArgs e) => Close();

    /// <summary>Shows the window on <paramref name="page"/> (general, voice, models, safety,
    /// shortcuts, privacy, about); null keeps the page it is on.</summary>
    internal void ShowPage(string? page)
    {
        var key = page?.Trim().ToLowerInvariant();
        if (key is not null && _pages.ContainsKey(key))
        {
            Select(key);
        }
        else if (Nav.SelectedItem is null)
        {
            Select("general");
        }
        WindowHelper.Show(this);
    }

    void Select(string key) =>
        Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().First(i => string.Equals(i.Tag as string, key, StringComparison.Ordinal));

    void OnNav(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem { Tag: string key } item)
        {
            return;
        }
        foreach (var (name, panel) in _pages)
        {
            panel.Visibility = name == key ? Visibility.Visible : Visibility.Collapsed;
        }
        PageTitle.Text = item.Content as string ?? key;
        PageScroll.ChangeView(null, 0, null, disableAnimation: true);
        CancelRecording();
        var first = _shown.Add(key);
        switch (key)
        {
            case "voice" when first:
                LoadVoiceDevices();
                break;
            case "models" when first:
                _ = LoadPicksAsync();
                break;
            case "privacy":
                RefreshMemory();
                RefreshConsent();
                if (first)
                {
                    LoadApps();
                    _ = ListNotesAsync();
                }
                break;
        }
    }

    void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            CancelRecording();
            return;
        }
        // Memory and consent change outside this window (a task, the disclosure).
        if (_shown.Contains("privacy"))
        {
            RefreshMemory();
            RefreshConsent();
        }
        RefreshKeys(_host.Settings.Current, force: false);
    }

    // ---------------------------------------------------------------- settings <-> controls

    void OnSettingsChanged(AppSettings next)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            Reload();
        }
        else
        {
            DispatcherQueue.TryEnqueue(Reload);
        }
    }

    /// <summary>Every control shows the saved settings again (without writing them back).</summary>
    void Reload()
    {
        if (_closed)
        {
            return;
        }
        var s = _host.Settings.Current;
        _loading = true;
        try
        {
            foreach (var load in _loaders)
            {
                load(s);
            }
        }
        finally
        {
            _loading = false;
        }
    }

    void Save(Action<AppSettings> change)
    {
        try
        {
            _host.Settings.Update(change);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowProblem("Not saved", "Freefall could not write its settings file: " + e.Message);
            Reload();
        }
    }

    void ShowProblem(string title, string message)
    {
        ProblemBar.Title = title;
        ProblemBar.Message = message;
        ProblemBar.IsOpen = true;
    }

    ToggleSwitch Toggle(Func<AppSettings, bool> get, Action<AppSettings, bool> set)
    {
        var t = new ToggleSwitch { MinWidth = 0 };
        _loaders.Add(s => t.IsOn = get(s));
        t.Toggled += (_, _) =>
        {
            if (!_loading && t.IsOn != get(_host.Settings.Current))
            {
                Save(s => set(s, t.IsOn));
            }
        };
        return t;
    }

    ComboBox Choice(IEnumerable<(string Value, string Label)> choices, Func<AppSettings, string> get, Action<AppSettings, string> set, double width = 220)
    {
        var box = new ComboBox { MinWidth = width };
        Ui.Fill(box, choices);
        _loaders.Add(s => Ui.Select(box, get(s)));
        box.SelectionChanged += (_, _) =>
        {
            if (!_loading && Ui.Selected(box) is { } v && v != get(_host.Settings.Current))
            {
                Save(s => set(s, v));
            }
        };
        return box;
    }

    /// <summary>A text setting, saved when the field loses focus or on Enter.</summary>
    TextBox Text(Func<AppSettings, string> get, Action<AppSettings, string> set, string placeholder, double width)
    {
        var box = new TextBox { Width = width, PlaceholderText = placeholder };
        _loaders.Add(s =>
        {
            if (box.FocusState == FocusState.Unfocused && box.Text != get(s))
            {
                box.Text = get(s);
            }
        });
        void Commit()
        {
            var v = box.Text.Trim();
            if (v != get(_host.Settings.Current))
            {
                Save(s => set(s, v));
            }
        }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                Commit();
            }
        };
        return box;
    }

    static TextBlock Section(string title) => new() { Text = title, Style = (Style)Application.Current.Resources["SectionHeader"] };

    /// <summary>A setting: its name and explanation on the left, its control on the right, more below.</summary>
    static Border Card(string title, object? hint, FrameworkElement? control, params UIElement[] below)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        text.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.WrapWholeWords });
        switch (hint)
        {
            case string s:
                text.Children.Add(Ui.Hint(s));
                break;
            case UIElement e:
                text.Children.Add(e);
                break;
        }
        grid.Children.Add(text);
        if (control is not null)
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            if (control is Control && string.IsNullOrEmpty(AutomationProperties.GetName(control)))
            {
                AutomationProperties.SetName(control, title);
            }
            Grid.SetColumn(control, 1);
            grid.Children.Add(control);
        }
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(grid);
        foreach (var b in below)
        {
            panel.Children.Add(b);
        }
        return new Border { Style = (Style)Application.Current.Resources["CardBorder"], Child = panel };
    }

    static StackPanel Row(params FrameworkElement[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var i in items)
        {
            i.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(i);
        }
        return row;
    }

    static Button IconButton(string glyph, string name)
    {
        var b = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 14 }, Padding = new Thickness(8, 6, 8, 6) };
        AutomationProperties.SetName(b, name);
        ToolTipService.SetToolTip(b, name);
        return b;
    }

    static Border Keycap(string text) => new()
    {
        CornerRadius = new CornerRadius(4),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(6, 2, 6, 2),
        BorderBrush = Ui.Res("CardStrokeColorDefaultBrush"),
        Background = Ui.Res("ControlFillColorDefaultBrush"),
        Child = new TextBlock { Text = text, FontFamily = Mono, FontSize = 12 },
    };

    static bool HasPrivateApp(AppSettings s) => s.CaptureMode == "app" && !string.IsNullOrWhiteSpace(s.PrivateApp);

    // ---------------------------------------------------------------- General

    void BuildGeneral()
    {
        var p = GeneralPage;
        p.Children.Add(Section("Behaviour"));
        var mode = new ComboBox { MinWidth = 170 };
        Ui.Fill(mode, [("dry-run", "Dry-run"), ("background", "Background"), ("guide", "Guide"), ("drive", "Drive")]);
        var driveItem = (ComboBoxItem)mode.Items[3];
        var modeText = Ui.Hint("");
        var backgroundBar = new InfoBar
        {
            Severity = InfoBarSeverity.Warning,
            IsClosable = false,
            Title = "Background needs an app",
            Message = "On Windows, Background acts in one app you pick. Pick it in Privacy; until then Freefall runs in Dry-run.",
        };
        var pick = new Button { Content = "Pick an app" };
        pick.Click += (_, _) => ShowPage("privacy");
        backgroundBar.ActionButton = pick;
        _loaders.Add(s =>
        {
            driveItem.IsEnabled = s.DriveConsent || s.Mode == "drive";
            Ui.Select(mode, s.Mode);
            modeText.Text = ModeNote(s);
            Ui.Open(backgroundBar, s.Mode == "background" && !HasPrivateApp(s));
        });
        mode.SelectionChanged += (_, _) =>
        {
            if (!_loading && Ui.Selected(mode) is { } m && m != _host.Settings.Current.Mode)
            {
                Save(s => s.Mode = m);
            }
        };
        p.Children.Add(Card("Input mode", modeText, mode, backgroundBar));
        p.Children.Add(Card("Show the companion", "The Drop shows where Freefall looks and acts.",
            Toggle(s => s.ShowBuddy, (s, v) => s.ShowBuddy = v)));
        p.Children.Add(Card("Keep it on screen when idle",
            "Off: the companion appears only while Freefall works, listens or asks you, and leaves a few seconds after.",
            Toggle(s => s.CompanionWhenIdle, (s, v) => s.CompanionWhenIdle = v)));
        p.Children.Add(Card("Follow the pointer", "While it is on screen and not working, the companion stays near your pointer.",
            Toggle(s => s.FollowCursor, (s, v) => s.FollowCursor = v)));
        p.Children.Add(Card("Companion speed", "How fast the companion flies to where Freefall works.",
            Choice([("slow", "Slow"), ("normal", "Normal"), ("fast", "Fast")], s => s.CursorSpeed, (s, v) => s.CursorSpeed = v, 140)));

        p.Children.Add(Section("Drawing on screen"));
        p.Children.Add(Card("Draw on screen", "Boxes, arrows, numbered steps, notes and written answers. Esc clears them; click one to dismiss it.",
            Toggle(s => s.DrawingOn, (s, v) => s.DrawingOn = v)));
        var visible = Toggle(s => s.DrawingsVisible, (s, v) => s.DrawingsVisible = v);
        _loaders.Add(s => visible.IsEnabled = s.DrawingOn);
        p.Children.Add(Card("The model sees its drawings",
            "On: the drawings are in the screenshots, so the model can check where it drew. Private mode never includes them.", visible));

        p.Children.Add(Section("Startup and updates"));
        p.Children.Add(Card("Start Freefall when I sign in", "Freefall waits in the notification area, ready for its shortcut.",
            Toggle(s => s.StartAtLogin, (s, v) => s.StartAtLogin = v)));
        var checkNow = new Button { Content = "Check now" };
        checkNow.Click += (_, _) => _host.ShowUpdates(checkNow: true);
        var daily = Toggle(s => s.DailyUpdateCheck, (s, v) => s.DailyUpdateCheck = v);
        AutomationProperties.SetName(daily, "Check for updates daily");
        p.Children.Add(Card("Check for updates daily",
            "Asks GitHub for a newer signed release and only tells you; nothing downloads without your OK.", Row(checkNow, daily)));

        p.Children.Add(Section("Brain"));
        var url = Text(s => s.BrainUrl, (s, v) => s.BrainUrl = v.Length == 0 ? new AppSettings().BrainUrl : v, "ws://127.0.0.1:8765/v1/session", 270);
        url.FontFamily = Mono;
        AutomationProperties.SetName(url, "Brain address");
        _retry.Click += (_, _) => _ = _host.Session.ConnectAsync();
        p.Children.Add(Card("Brain address", _brainStatus, Row(_retry, url)));
        p.Children.Add(Card("Start the brain automatically",
            "When nothing answers at a local brain address, Freefall starts one with your model and keys. Off: you start it yourself.",
            Toggle(s => s.AutoStartBrain, (s, v) => s.AutoStartBrain = v)));
        var python = Text(s => s.BrainPython, (s, v) => s.BrainPython = v, "Found automatically", 230);
        AutomationProperties.SetName(python, "Python with the brain");
        var browse = IconButton("\uE8DA", "Browse for the brain's Python");
        browse.Click += OnBrowsePython;
        var pythonText = Ui.Hint("");
        _loaders.Add(s => pythonText.Text = (BrainService.Python(s, _host.AppDir), s.BrainPython.Trim().Length > 0) switch
        {
            ({ } found, false) => $"Found automatically: {found}",
            (not null, true) => "Freefall uses this Python for its brain.",
            (null, false) => "No Python with the brain was found. Reinstall Freefall, or pick python.exe in a venv with the brain installed.",
            (null, true) => "This Python was not found. Pick python.exe in a venv with the brain installed, or clear the field to find one automatically.",
        });
        p.Children.Add(Card("Python with the brain", pythonText, Row(python, browse)));
        var openLog = new Button { Content = "Open brain log" };
        openLog.Click += OnOpenLog;
        p.Children.Add(Card("Brain log", $"The brain's output, keys removed: {_host.BrainLog.FilePath}", openLog, _brainNotes));

        p.Children.Add(Section("Setup"));
        var again = new Button { Content = "Run onboarding again" };
        again.Click += (_, _) => _host.ShowOnboarding();
        p.Children.Add(Card("Onboarding", "Opens the first-run setup. Your settings, keys and consent stay.", again));
    }

    /// <summary>What the picked mode does, and why it runs as Dry-run when it cannot run yet.</summary>
    static string ModeNote(AppSettings s)
    {
        var text = StatusLine.ModeDescription(s.Mode);
        if (s.EffectiveMode == s.Mode)
        {
            return text;
        }
        if (ProviderCatalog.ByVendor(s.Provider).Scripted)
        {
            return text + " The Demo model only plans, so this runs as Dry-run.";
        }
        // Background without an app: the bar under the mode says why.
        return s.Mode == "drive" ? text + " Drive needs your consent first (Safety > Allow Drive mode); Dry-run until then." : text;
    }

    void RefreshBrain()
    {
        if (_closed)
        {
            return;
        }
        var s = _host.Session;
        var text = StatusLine.Status(s);
        if (s.Connection == Connection.Unreachable && s.ConnectionDetail is { Length: > 0 } detail)
        {
            text += ": " + detail;
        }
        else if (s.Connection == Connection.Connected && !s.Verified)
        {
            text += " · a brain this app did not start";
        }
        _brainStatus.Text = text;
        _retry.Visibility = s.Connection == Connection.Unreachable ? Visibility.Visible : Visibility.Collapsed;
        _brainNotes.Children.Clear();
        foreach (var note in s.BrainNotes)
        {
            _brainNotes.Children.Add(Ui.Hint(note));
        }
        _brainNotes.Visibility = s.BrainNotes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    async void OnBrowsePython(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder,
            };
            picker.FileTypeFilter.Add(".exe");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHelper.Handle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is not null && !_closed)
            {
                Save(s => s.BrainPython = file.Path);
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                ShowProblem("No file picked", "The file picker did not open: " + ex.Message + " Type the path to python.exe instead.");
            }
        }
    }

    void OnOpenLog(object sender, RoutedEventArgs e)
    {
        var path = _host.BrainLog.FilePath;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(File.Exists(path) ? path : Path.GetDirectoryName(path)!) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            ShowProblem("The log did not open", ex.Message + " It is at " + path);
        }
    }

    // ---------------------------------------------------------------- Safety

    void BuildSafety()
    {
        var p = SafetyPage;
        p.Children.Add(Section("Confirmations"));
        p.Children.Add(Card("Ask before risky steps",
            "Ask before sending, deleting, paying or entering credentials. Off: ask only before quitting an app or closing a window or tab.",
            Toggle(s => s.ConfirmRisky, (s, v) => s.ConfirmRisky = v)));
        var countdown = new NumberBox
        {
            Minimum = 1,
            Maximum = 10,
            SmallChange = 1,
            LargeChange = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 130,
        };
        _loaders.Add(s => countdown.Value = s.CountdownClamped);
        countdown.ValueChanged += (_, a) =>
        {
            if (_loading)
            {
                return;
            }
            if (double.IsNaN(a.NewValue))
            {
                Reload();
                return;
            }
            var v = (int)Math.Clamp(Math.Round(a.NewValue), 1, 10);
            if (v != _host.Settings.Current.Countdown)
            {
                Save(s => s.Countdown = v);
            }
            else if (v != a.NewValue)
            {
                Reload();
            }
        };
        p.Children.Add(Card("Countdown (seconds)", "How long a confirmation waits. If you don't choose Now, Freefall does not do it.", countdown));

        p.Children.Add(Section("Drive mode"));
        var drive = new ToggleSwitch { MinWidth = 0 };
        _loaders.Add(s => drive.IsOn = s.DriveConsent);
        drive.Toggled += async (_, _) =>
        {
            if (_loading || drive.IsOn == _host.Settings.Current.DriveConsent)
            {
                return;
            }
            if (!drive.IsOn)
            {
                // Revoking consent never leaves Drive picked.
                Save(s =>
                {
                    s.DriveConsent = false;
                    if (s.Mode == "drive")
                    {
                        s.Mode = "dry-run";
                    }
                });
                return;
            }
            var yes = false;
            try
            {
                yes = await Ui.ConfirmAsync(Content.XamlRoot, "Allow Drive mode?", DriveConsentText(), "Allow Drive mode");
            }
            catch (Exception ex)
            {
                ShowProblem("Drive mode was not allowed", ex.Message);
            }
            if (_closed)
            {
                return;
            }
            if (yes)
            {
                Save(s => s.DriveConsent = true);
            }
            else
            {
                Reload();
            }
        };
        p.Children.Add(Card("Allow Drive mode",
            "Drive uses your real mouse and keyboard. Moving the mouse or typing takes over; Esc twice stops everything.", drive));

        p.Children.Add(Section("Safety check"));
        p.Children.Add(Card("Safety check",
            "Checks each risky step before it runs. The offline check sends nothing; a hosted one gets the step's text and needs that company's key (Models).",
            Choice(ProviderCatalog.DeciderChoices, s => s.Decider, (s, v) => s.Decider = v, 240)));

        p.Children.Add(Section("Stop"));
        p.Children.Add(Card("Stop everything",
            "Esc twice always stops everything and cannot be changed. It may not reach Freefall while a window running as administrator has focus: click another window first, or use Stop in Freefall's window.",
            Row(Keycap("Esc"), Keycap("Esc"))));
    }

    static StackPanel DriveConsentText()
    {
        var panel = new StackPanel { Spacing = 10, MaxWidth = 420 };
        foreach (var line in (string[])
                 [
                     "Drive uses your real mouse and keyboard: Freefall moves the pointer, clicks and types for you, in the app in front.",
                     "Moving the mouse or typing takes over. Freefall stops acting the moment you do.",
                     "Press Esc twice to stop everything, any time.",
                     "Windows running as administrator do not receive Freefall's stop keys: while one has focus, Esc twice may not reach Freefall. Click another window first, or use Stop in Freefall's window.",
                     "Risky steps still ask first while Ask before risky steps is on.",
                 ])
        {
            panel.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.WrapWholeWords });
        }
        return panel;
    }

    // ---------------------------------------------------------------- About

    const string ProjectPage = "https://github.com/Jdubin1417/freefall";

    void BuildAbout()
    {
        var p = AboutPage;
        var head = new Grid { ColumnSpacing = 14, Margin = new Thickness(0, 4, 0, 8) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(new Viewbox
        {
            Width = 40,
            Height = 40,
            Child = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), "M2,2 L13.3,5.25 A6.5,6.5 0 1 1 5.25,13.3 Z"),
                Fill = Ui.Res("FreefallAccentBrush"),
            },
        });
        var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new TextBlock { Text = "Freefall", Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
        name.Children.Add(Ui.Hint($"Version {UpdateService.AppVersion()} · Open source, model-agnostic · MIT License"));
        Grid.SetColumn(name, 1);
        head.Children.Add(name);
        p.Children.Add(head);

        p.Children.Add(Card("Project", "Source code, releases and documentation.",
            new HyperlinkButton { Content = "github.com/Jdubin1417/freefall", NavigateUri = new Uri(ProjectPage) }));
        p.Children.Add(Card("Report a problem", "Opens a new issue on GitHub. Copy a report first and paste it in.",
            new HyperlinkButton { Content = "Open an issue", NavigateUri = new Uri(ProjectPage + "/issues/new") }));
        var update = new Button { Content = "Check for updates…" };
        update.Click += (_, _) => _host.ShowUpdates(checkNow: true);
        p.Children.Add(Card("Updates", "Asks GitHub for a newer signed release. Nothing downloads without your OK.", update));
        var copied = Ui.Hint("");
        copied.Visibility = Visibility.Collapsed;
        var report = new Button { Content = "Copy a report" };
        report.Click += (_, _) =>
        {
            try
            {
                CommandWindow.CopyText(_host.ReportText());
                copied.Text = "Copied. Paste it into a GitHub issue.";
                copied.Visibility = Visibility.Visible;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or IOException)
            {
                copied.Text = "Could not copy: " + ex.Message;
                copied.Visibility = Visibility.Visible;
            }
        };
        p.Children.Add(Card("Something not working?", DiagnosticReport.Contents, report, copied));
        p.Children.Add(Card("License", "Freefall is free software under the MIT License.",
            new HyperlinkButton { Content = "Read the license", NavigateUri = new Uri(ProjectPage + "/blob/main/LICENSE") }));
    }
}
