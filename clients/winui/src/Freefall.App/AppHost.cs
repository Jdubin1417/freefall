using Freefall.App.Shell;
using Freefall.App.Views;
using Freefall.Core.Brain;
using Freefall.Core.Consent;
using Freefall.Core.History;
using Freefall.Core.Interop;
using Freefall.Core.Memory;
using Freefall.Core.Secrets;
using Freefall.Core.Session;
using Freefall.Core.Settings;
using Freefall.Core.Updates;
using Freefall.Overlay;
using Freefall.Voice;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Freefall.App;

/// <summary>Runs work on the WinUI thread.</summary>
internal sealed class QueueDispatcher(DispatcherQueue queue) : IDispatcher
{
    public void Post(Action action)
    {
        if (!queue.TryEnqueue(() => action()))
        {
            System.Diagnostics.Debug.WriteLine("freefall: the UI thread is gone; dropped work");
        }
    }
}

/// <summary>
/// Everything the app is made of, created once on the UI thread: settings,
/// keys, the brain, the session, the overlay, voice, the tray icon, global
/// shortcuts and the windows. Windows are created on first use and hidden,
/// not destroyed, when closed.
/// </summary>
internal sealed class AppHost : IDisposable
{
    public DispatcherQueue Queue { get; }
    public SettingsStore Settings { get; }
    public ISecretStore Secrets { get; } = new CredentialStore();
    public ConsentStore Consent { get; } = new(AppPaths.Consent);
    public HistoryStore History { get; } = new(AppPaths.History);
    public MemoryStore Memory { get; } = new(AppPaths.Memory);
    public INativeClient Native { get; }
    public BrainLog BrainLog { get; } = new();
    public BrainService Brain { get; }
    public SessionController Session { get; }
    public VoiceController Voice { get; }
    public OverlayController? Overlay { get; private set; }
    public string AppDir { get; } = AppContext.BaseDirectory;
    public UpdateService Updates { get; }
    public UpdateStateStore UpdateState { get; } = new();

    /// <summary>Why the native client could not load, if it could not.</summary>
    public string? NativeProblem { get; }

    /// <summary>Shortcuts Windows refused (another app holds them).</summary>
    public IReadOnlyList<string> RefusedShortcuts { get; private set; } = [];

    readonly MessageWindow _messages;
    readonly TrayIcon _tray;
    readonly HotkeyManager _hotkeys;
    AppSettings _applied;
    CommandWindow? _command;
    SettingsWindow? _settingsWindow;
    HistoryWindow? _historyWindow;
    OnboardingWindow? _onboarding;
    DisclosureWindow? _disclosure;
    UpdateWindow? _updateWindow;
    readonly CancellationTokenSource _lifetime = new();
    DispatcherQueueTimer? _updateTimer;
    bool _checkingDaily;

    public AppHost(DispatcherQueue queue)
    {
        Queue = queue;
        Settings = new SettingsStore();
        Updates = new UpdateService(Settings, AppDir, UpdateService.AppVersion());
        _applied = Settings.Current.Clone();
        try
        {
            Native = new NativeClient();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            NativeProblem = $"Freefall's client library could not load ({e.Message}). Reinstall Freefall.";
            Native = new UnavailableNative(NativeProblem);
        }
        Brain = new BrainService(Native, Secrets, BrainLog, AppDir);
        Session = new SessionController(Native, Settings, Consent, Brain, History, Memory, new QueueDispatcher(queue));
        Voice = new VoiceController(Session, Settings, a => queue.TryEnqueue(() => a()));
        _messages = new MessageWindow();
        _tray = new TrayIcon(_messages, Path.Combine(AppDir, "Assets", "AppIcon.ico"));
        _hotkeys = new HotkeyManager(_messages, queue);
    }

    public void Start(bool background, bool fake)
    {
        Session.FakeBackends = fake;
        Overlay = new OverlayController(Session, Settings, Native);
        Overlay.Start();
        Voice.Changed += () => Overlay?.SetMicLevel(Voice.Listening, Voice.MicLevel);

        _tray.Clicked += () => ToggleCommandBox();
        _tray.MenuItems = TrayMenu;
        _hotkeys.TalkDown += Voice.TalkDown;
        _hotkeys.TalkUp += Voice.TalkUp;
        _hotkeys.Open += () => ShowCommandBox(nearTray: false);
        _hotkeys.Stop += Session.Stop;
        RegisterShortcuts();

        Session.ConsentNeeded += ShowDisclosure;
        Session.StateChanged += UpdateTray;
        Settings.Changed += OnSettingsChanged;
        UpdateTray();

        if (!Settings.Current.Onboarded)
        {
            ShowOnboarding();
            return;
        }
        _ = Session.ConnectAsync();
        if (!background)
        {
            ShowCommandBox(nearTray: false);
        }
        // The opt-in daily check: at start, then hourly while the app runs (it asks at most once a day).
        _ = DailyUpdateCheckAsync();
        _updateTimer = Queue.CreateTimer();
        _updateTimer.Interval = TimeSpan.FromHours(1);
        _updateTimer.Tick += (_, _) => _ = DailyUpdateCheckAsync();
        _updateTimer.Start();
    }

    async Task DailyUpdateCheckAsync()
    {
        if (_checkingDaily || _disposed)
        {
            return;
        }
        _checkingDaily = true;
        try
        {
            var outcome = await Updates.CheckIfDueAsync(UpdateState, Settings.Current.DailyUpdateCheck, DateTimeOffset.UtcNow, _lifetime.Token);
            if (outcome is not null && !_disposed &&
                UpdateService.Next(outcome, UpdateTrigger.Daily, UpdateState.Current.SkippedVersion) is { Kind: UpdateNextKind.NotifyOnly } next)
            {
                _tray.Notify("Freefall update", (next.Message ?? outcome.Message) + " Right-click the Freefall icon and pick Check for updates.");
            }
        }
        catch (OperationCanceledException)
        {
            // The app is quitting.
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            BrainLog.Write("daily update check failed: " + Core.Diagnostics.Redactor.Scrub(e.Message));
        }
        finally
        {
            _checkingDaily = false;
        }
    }

    void RegisterShortcuts()
    {
        var s = Settings.Current;
        RefusedShortcuts = _hotkeys.Register(s.TalkShortcut, s.OpenShortcut, s.StopShortcut);
    }

    IReadOnlyList<(string? Label, bool Enabled, Action? Action)> TrayMenu() =>
    [
        ("Open Freefall", true, () => ShowCommandBox(nearTray: true)),
        ("Stop everything", Session.CurrentTask is { Running: true } || Session.LiveOn, Session.Stop),
        (null, false, null),
        ("History…", true, ShowHistory),
        ("Check for updates…", true, () => ShowUpdates(checkNow: true)),
        ("Settings…", true, () => ShowSettings()),
        (null, false, null),
        ("Quit Freefall", true, Quit),
    ];

    void UpdateTray()
    {
        _tray.SetTooltip(StatusLine.Tooltip(Session));
    }

    void OnSettingsChanged(AppSettings next)
    {
        var before = _applied;
        _applied = next.Clone();
        if (before.TalkShortcut != next.TalkShortcut || before.OpenShortcut != next.OpenShortcut || before.StopShortcut != next.StopShortcut)
        {
            RegisterShortcuts();
        }
        if (before.StartAtLogin != next.StartAtLogin)
        {
            StartupRegistration.Set(next.StartAtLogin);
        }
        if (before.SeeFreefall != next.SeeFreefall)
        {
            foreach (var w in new Window?[] { _command, _settingsWindow, _historyWindow, _onboarding, _disclosure, _updateWindow })
            {
                if (w is not null)
                {
                    Shell.Native.ExcludeFromCapture(WindowHelper.Handle(w), !next.SeeFreefall);
                }
            }
        }
        if (!next.Onboarded)
        {
            return;
        }
        if (BrainChanged(before, next))
        {
            Session.Restart(brainToo: true);
        }
        else if (SessionChanged(before, next))
        {
            Session.Restart(brainToo: false);
        }
    }

    /// <summary>The brain reads these when it starts: a change restarts it.</summary>
    static bool BrainChanged(AppSettings a, AppSettings b) =>
        a.Provider != b.Provider || a.Model != b.Model || a.Decider != b.Decider || a.Stt != b.Stt ||
        a.SttLanguage != b.SttLanguage || a.VoiceLocal != b.VoiceLocal || a.BrainUrl != b.BrainUrl ||
        a.BrainPython != b.BrainPython || a.AutoStartBrain != b.AutoStartBrain || a.AllowCleartextHttp != b.AllowCleartextHttp ||
        !a.BaseUrls.OrderBy(kv => kv.Key).SequenceEqual(b.BaseUrls.OrderBy(kv => kv.Key));

    /// <summary>A session fixes these at session.create: a change opens a new session.</summary>
    static bool SessionChanged(AppSettings a, AppSettings b) =>
        a.EffectiveMode != b.EffectiveMode || a.CaptureMode != b.CaptureMode || a.PrivateApp != b.PrivateApp ||
        a.DriveConsent != b.DriveConsent || a.ConfirmRisky != b.ConfirmRisky || a.Countdown != b.Countdown ||
        a.DrawingOn != b.DrawingOn || a.DrawingsVisible != b.DrawingsVisible;

    /// <summary>A key was saved or removed in Settings: the brain gets keys only when it starts.</summary>
    public void KeysChanged() => Session.Restart(brainToo: true);

    // ---------------------------------------------------------------- windows

    public void ToggleCommandBox()
    {
        if (_command is not null && _command.AppWindow.IsVisible)
        {
            _command.HideBox();
        }
        else
        {
            ShowCommandBox(nearTray: true);
        }
    }

    public void ShowCommandBox(bool nearTray)
    {
        if (!Settings.Current.Onboarded)
        {
            ShowOnboarding();
            return;
        }
        _command ??= new CommandWindow(this);
        _command.ShowBox(nearTray);
    }

    public void ShowSettings(string? page = null)
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(this);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        _settingsWindow.ShowPage(page);
    }

    public void ShowHistory()
    {
        if (_historyWindow is null)
        {
            _historyWindow = new HistoryWindow(this);
            _historyWindow.Closed += (_, _) => _historyWindow = null;
        }
        WindowHelper.Show(_historyWindow);
    }

    public void ShowOnboarding()
    {
        if (_onboarding is null)
        {
            _onboarding = new OnboardingWindow(this);
            _onboarding.Closed += (_, _) => _onboarding = null;
        }
        WindowHelper.Show(_onboarding);
    }

    /// <summary>"Check for updates…": one update window; <paramref name="checkNow"/> asks GitHub unless it is already busy.</summary>
    public void ShowUpdates(bool checkNow)
    {
        if (_updateWindow is null)
        {
            _updateWindow = new UpdateWindow(this);
            _updateWindow.Closed += (_, _) => _updateWindow = null;
        }
        _updateWindow.ShowWindow(checkNow);
    }

    /// <summary>The user finished (or skipped through) onboarding.</summary>
    public void Onboarded()
    {
        Settings.Update(s =>
        {
            s.Onboarded = true;
            s.OnboardingStep = "";
        });
        _ = Session.ConnectAsync();
        ShowCommandBox(nearTray: false);
    }

    void ShowDisclosure(ConsentRequest request)
    {
        _disclosure?.Close();
        _disclosure = new DisclosureWindow(this, request);
        _disclosure.Closed += (_, _) => _disclosure = null;
        WindowHelper.Show(_disclosure);
    }

    public void Quit()
    {
        Dispose();
        Application.Current.Exit();
    }

    public void LogCrash(Exception e) =>
        BrainLog.Write("app error: " + Core.Diagnostics.Redactor.Scrub(e.ToString()));

    /// <summary>"Copy a report": what helps fix a problem, never keys, requests or the screen.</summary>
    public string ReportText() =>
        Core.Diagnostics.DiagnosticReport.Build(
            Settings.Current, Session, Secrets, BrainLog, Core.Updates.UpdateService.AppVersion(), History,
            Brain.Started?.OwnerToken is { } token ? [token] : null);

    bool _disposed;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _updateTimer?.Stop();
        _lifetime.Cancel();
        _lifetime.Dispose();
        _hotkeys.Dispose();
        _tray.Dispose();
        Voice.Dispose();
        Overlay?.Dispose();
        Session.Shutdown();
        Session.Dispose();
        Brain.Dispose();
        _messages.Dispose();
    }
}
