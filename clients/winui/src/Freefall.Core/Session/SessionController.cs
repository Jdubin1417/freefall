using System.Globalization;
using System.Text.Json.Nodes;
using Freefall.Core.Brain;
using Freefall.Core.Consent;
using Freefall.Core.History;
using Freefall.Core.Interop;
using Freefall.Core.Memory;
using Freefall.Core.Overlay;
using Freefall.Core.Protocol;
using Freefall.Core.Settings;

namespace Freefall.Core.Session;

/// <summary>Runs work on the UI thread.</summary>
public interface IDispatcher
{
    void Post(Action action);
}

/// <summary>Runs work at once, on the calling thread (tests).</summary>
public sealed class InlineDispatcher : IDispatcher
{
    public void Post(Action action) => action();
}

/// <summary>Finds or starts the brain (BrainService, or a fake in tests).</summary>
public interface IBrainProvider
{
    Task<(string Url, string? OwnerToken, IReadOnlyList<string> Notes)> EnsureAsync(AppSettings s, CancellationToken ct);

    void Stop();
}

public enum Connection
{
    Off,
    StartingBrain,
    Connecting,
    Connected,
    Unreachable,
}

public sealed class StepView
{
    public required string CmdId { get; init; }
    public required string Line { get; init; }
    /// <summary>planned, running, ok or failed.</summary>
    public string Status { get; set; } = "planned";
    public string? Error { get; set; }
    public string? Via { get; set; }
    public double?[] Timings { get; } = new double?[6];
}

public sealed class TaskView
{
    public string TaskId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Request { get; set; } = "";
    /// <summary>starting, active, queued, done or stopped.</summary>
    public string State { get; set; } = "starting";
    public DateTimeOffset Started { get; set; }
    public DateTimeOffset? Ended { get; set; }
    public List<string> Notes { get; set; } = [];
    public List<StepView> Steps { get; } = [];
    public bool Replay { get; set; }
    public double ConfirmWaitSeconds { get; set; }

    public bool Running => State is "starting" or "active" or "queued";
}

public sealed record PendingConfirm(string Id, string Summary, double Seconds, DateTimeOffset Asked);

/// <summary>The disclosure the user must accept before anything is sent.</summary>
public sealed record ConsentRequest(
    IReadOnlyList<string> Recipients,
    IReadOnlyList<string> NewOnes,
    bool FirstTime,
    string Line,
    string Question,
    bool ForLive);

/// <summary>
/// The app's session with the brain (the Mac app's AppState and ClientSession
/// together): starts or finds the brain, opens a session through the native
/// client, holds requests until the user has accepted the recipients the brain
/// names, and turns events into the state the windows and the overlay show.
/// Every state change happens on the UI thread (<see cref="IDispatcher"/>).
/// </summary>
public sealed class SessionController : IDisposable
{
    /// <summary>A confirmation never takes a yes in its first half second
    /// (a click or key meant for something else must not approve it).</summary>
    public static readonly TimeSpan ConfirmGuard = TimeSpan.FromMilliseconds(500);

    readonly INativeClient _native;
    readonly SettingsStore _settings;
    readonly ConsentStore _consent;
    readonly IBrainProvider _brain;
    readonly HistoryStore _history;
    readonly MemoryStore _memory;
    readonly IDispatcher _ui;
    readonly ReconnectPolicy _policy;
    readonly Func<DateTimeOffset> _now;

    IClientSession? _session;
    int _generation;
    bool _connecting;
    bool _opened;
    bool _consentPending;
    bool _liveAfterConsent;
    bool _wasConnected;
    int _reconnectAttempt;
    string? _brainUrl;
    readonly List<string> _pending = [];
    readonly object _audioGate = new();
    readonly List<byte[]> _pendingAudio = [];
    volatile bool _ready;

    public SessionController(
        INativeClient native,
        SettingsStore settings,
        ConsentStore consent,
        IBrainProvider brain,
        HistoryStore history,
        MemoryStore memory,
        IDispatcher ui,
        ReconnectPolicy? policy = null,
        Func<DateTimeOffset>? now = null)
    {
        _native = native;
        _settings = settings;
        _consent = consent;
        _brain = brain;
        _history = history;
        _memory = memory;
        _ui = ui;
        _policy = policy ?? new ReconnectPolicy();
        _now = now ?? (() => DateTimeOffset.Now);
    }

    /// <summary>Fake backends for every session (a first look without sharing the screen).</summary>
    public bool FakeBackends { get; set; }

    // ------------------------------------------------------------ state

    public Connection Connection { get; private set; } = Connection.Off;

    /// <summary>Why it is unreachable, or what it is doing.</summary>
    public string? ConnectionDetail { get; private set; }

    public RecipientList? Recipients { get; private set; }

    /// <summary>The brain proved it is the one this app started.</summary>
    public bool Verified { get; private set; }

    public IReadOnlyList<string> BrainNotes { get; private set; } = [];

    /// <summary>The session's mode and Private app (fixed at session.create).</summary>
    public string Mode { get; private set; } = "dry-run";

    public string? PrivateApp { get; private set; }

    public string Label { get; private set; } = "Idle";

    public string? LabelDetail { get; private set; }

    public TaskView? CurrentTask { get; private set; }

    public IReadOnlyList<TaskView> Recent => _recent;

    readonly List<TaskView> _recent = [];

    public string? Answer { get; private set; }

    public Notice? Problem { get; private set; }

    public PendingConfirm? Confirm { get; private set; }

    public bool LiveOn { get; private set; }

    public string? LiveProvider { get; private set; }

    public string? UserTranscript { get; private set; }

    public string? AgentTranscript { get; private set; }

    public bool Talking { get; private set; }

    public bool Ready => _ready;

    public FrameSent? LastFrame { get; private set; }

    // ------------------------------------------------------------ events (UI thread unless noted)

    public event Action? StateChanged;

    public event Action<ConsentRequest>? ConsentNeeded;

    public event Action<PendingConfirm>? ConfirmRequested;

    public event Action<ConfirmAnswered>? ConfirmClosed;

    /// <summary>A draw or point line: show it, then call <see cref="MarkDone"/>.</summary>
    public event Action<MarkRequest>? MarkRequested;

    /// <summary>Everything the overlay follows: frames, acting, executed, labels, say, ink,
    /// safety, tasks, Live, nacks, Esc.</summary>
    public event Action<SessionEvent>? Overlay;

    /// <summary>Agent voice, PCM16 24 kHz mono, on the session's thread (for the audio player).</summary>
    public event Action<byte[]>? VoiceReceived;

    /// <summary>Drop queued agent voice (barge-in, a new recording, Live off).</summary>
    public event Action? VoiceFlush;

    /// <summary>The brain could not transcribe a recording: transcribe it on this PC.</summary>
    public event Action<BrainError>? SpeechFallback;

    public event Action<Notice>? NoticeRaised;

    /// <summary>A spoken reply to read aloud (Settings > Voice > Speak replies).</summary>
    public event Action<string>? SayReceived;

    void Changed() => StateChanged?.Invoke();

    // ------------------------------------------------------------ connection

    /// <summary>Connect (starting the brain first when needed). Safe to call again.</summary>
    public async Task ConnectAsync()
    {
        if (_session is not null || _connecting)
        {
            return;
        }
        _connecting = true;
        var gen = ++_generation;
        var s = _settings.Current;
        SetConnection(Connection.StartingBrain, "Starting the brain");
        try
        {
            var (url, token, notes) = await System.Threading.Tasks.Task.Run(() => _brain.EnsureAsync(s, CancellationToken.None)).ConfigureAwait(false);
            var options = OptionsFor(s, url, token);
            _ui.Post(() =>
            {
                if (gen != _generation)
                {
                    return;
                }
                _brainUrl = url;
                BrainNotes = notes;
                Verified = false;
                Mode = options.Mode;
                PrivateApp = options.Private;
                SetConnection(Connection.Connecting, "Connecting to the brain");
            });
            var session = _native.Open(options, json => OnJson(gen, json), pcm => OnVoice(gen, pcm));
            _ui.Post(() =>
            {
                _connecting = false;
                if (gen != _generation)
                {
                    session.Dispose();
                    return;
                }
                _session = session;
                TryFlush();
            });
        }
        catch (Exception e) when (e is BrainException or SessionRefusedException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or IOException or System.ComponentModel.Win32Exception)
        {
            _ui.Post(() =>
            {
                _connecting = false;
                if (gen == _generation)
                {
                    Lost(e.Message);
                }
            });
        }
    }

    internal SessionOptions OptionsFor(AppSettings s, string url, string? token)
    {
        var isPrivate = s.CaptureMode == "app" && !string.IsNullOrWhiteSpace(s.PrivateApp);
        var caps = new List<string> { "live", "voice.out" };
        if (s.DrawingOn)
        {
            caps.Add("draw");
            if (s.DrawingsVisible && !isPrivate)
            {
                caps.Add("draw.visible");
            }
        }
        return new SessionOptions
        {
            Brain = url,
            Mode = s.EffectiveMode,
            Private = isPrivate ? s.PrivateApp.Trim() : null,
            DriveConsent = s.DriveConsent,
            OwnerToken = token,
            Confirmations = s.ConfirmRisky,
            ConfirmWaitSeconds = s.CountdownClamped,
            Capabilities = caps,
            Overlay = true,
            Fake = FakeBackends,
        };
    }

    /// <summary>Close the session and connect again (settings changed). <paramref name="brainToo"/>:
    /// also restart the app's brain (model, keys, voice).</summary>
    public void Restart(bool brainToo)
    {
        CloseSession();
        if (brainToo)
        {
            _brain.Stop();
        }
        _reconnectAttempt = 0;
        _ = ConnectAsync();
    }

    /// <summary>Close everything (Quit).</summary>
    public void Shutdown()
    {
        CloseSession();
        _brain.Stop();
        SetConnection(Connection.Off, "Not sending anything.");
    }

    void CloseSession()
    {
        _generation++;
        _ready = false;
        _opened = false;
        _consentPending = false;
        _connecting = false;
        var s = _session;
        _session = null;
        s?.Dispose();
        if (LiveOn)
        {
            LiveOn = false;
            VoiceFlush?.Invoke();
        }
        Confirm = null;
    }

    void SetConnection(Connection c, string? detail)
    {
        Connection = c;
        ConnectionDetail = detail;
        Changed();
    }

    void Lost(string reason)
    {
        var s = _session;
        _session = null;
        _ready = false;
        _opened = false;
        s?.Dispose();
        if (CurrentTask is { Running: true })
        {
            FinishTask("stopped");
        }
        if (_wasConnected && _policy.DelayBefore(_reconnectAttempt + 1) is double delay)
        {
            _reconnectAttempt++;
            var notice = Notice.Reconnecting(reason, _reconnectAttempt, _policy.Tries);
            Raise(notice);
            SetConnection(Connection.Connecting, notice.Short);
            var gen = ++_generation;
            _ = System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(delay)).ContinueWith(
                _ => _ui.Post(() =>
                {
                    if (gen == _generation)
                    {
                        _ = ConnectAsync();
                    }
                }),
                TaskScheduler.Default);
            return;
        }
        if (_wasConnected)
        {
            Raise(Notice.GaveUp(reason, _policy.Tries));
        }
        _wasConnected = false;
        _reconnectAttempt = 0;
        SetConnection(Connection.Unreachable, reason);
    }

    void Raise(Notice n)
    {
        Problem = n;
        NoticeRaised?.Invoke(n);
        Changed();
    }

    // ------------------------------------------------------------ native callbacks (session thread)

    void OnJson(int gen, string json)
    {
        SessionEvent e;
        try
        {
            e = EventParser.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return;
        }
        _ui.Post(() =>
        {
            if (gen == _generation)
            {
                Handle(e);
            }
        });
    }

    void OnVoice(int gen, byte[] pcm)
    {
        if (gen == _generation)
        {
            VoiceReceived?.Invoke(pcm);
        }
    }

    // ------------------------------------------------------------ events (UI thread)

    internal void Handle(SessionEvent e)
    {
        switch (e)
        {
            case SessionCreated c:
                OnCreated(c);
                break;
            case HostOpened o:
                _opened = true;
                Verified = o.Verified;
                Mode = o.Mode;
                PrivateApp = o.Private;
                if (_reconnectAttempt > 0)
                {
                    Raise(Notice.Reconnected);
                }
                _reconnectAttempt = 0;
                _wasConnected = true;
                if (!_consentPending)
                {
                    SetConnection(Connection.Connected, null);
                }
                TryFlush();
                break;
            case HostEnded ended:
                OnEnded(ended);
                break;
            case LabelUpdated l:
                Label = l.Label;
                LabelDetail = l.Detail;
                Overlay?.Invoke(e);
                Changed();
                break;
            case CommandsBatch b:
                if (CurrentTask is not null)
                {
                    foreach (var cmd in b.Commands.Where(cmd => CurrentTask.Steps.All(st => st.CmdId != cmd.CmdId)))
                    {
                        CurrentTask.Steps.Add(new StepView { CmdId = cmd.CmdId, Line = cmd.Line });
                    }
                }
                Overlay?.Invoke(e);
                Changed();
                break;
            case CommandActing a:
                if (Step(a.CmdId) is { } running)
                {
                    running.Status = "running";
                }
                Overlay?.Invoke(e);
                Changed();
                break;
            case CommandExecuted x:
                if (Step(x.CmdId) is { } done)
                {
                    done.Status = x.Ok ? "ok" : "failed";
                    done.Error = x.Error;
                    done.Via = x.Via;
                }
                Overlay?.Invoke(e);
                Changed();
                break;
            case ClockReport clock:
                if (Step(clock.CmdId) is { } timed)
                {
                    // Milliseconds: See, Send, Think, Act, App, Check (the Mac app's step timings).
                    double?[] t = [clock.Observe, clock.Network, clock.Inference, clock.Dispatch, clock.App, clock.Feedback];
                    Array.Copy(t, timed.Timings, 6);
                }
                Changed();
                break;
            case TaskUpdated t:
                OnTask(t);
                Overlay?.Invoke(e);
                break;
            case Say say:
                Answer = say.Text;
                SayReceived?.Invoke(say.Text);
                Overlay?.Invoke(e);
                Changed();
                break;
            case BrainError err:
                OnError(err);
                break;
            case ConfirmRequest r:
                var wait = Math.Min(r.CountdownS > 0 ? r.CountdownS : 10, _settings.Current.CountdownClamped);
                Confirm = new PendingConfirm(r.ConfirmId, r.Summary, wait, _now());
                ConfirmRequested?.Invoke(Confirm);
                Overlay?.Invoke(e);
                Changed();
                break;
            case ConfirmAnswered answered:
                if (Confirm?.Id == answered.ConfirmId)
                {
                    if (CurrentTask is not null)
                    {
                        CurrentTask.ConfirmWaitSeconds += (_now() - Confirm.Asked).TotalSeconds;
                    }
                    Confirm = null;
                }
                ConfirmClosed?.Invoke(answered);
                Changed();
                break;
            case MarkRequest m:
                if (MarkRequested is null)
                {
                    MarkDone(m.CmdId, true, null); // nothing to draw on: acknowledge
                }
                else
                {
                    MarkRequested.Invoke(m);
                }
                break;
            case FrameSent f:
                LastFrame = f;
                Overlay?.Invoke(e);
                break;
            case LiveState live:
                LiveOn = live.On;
                LiveProvider = live.Provider;
                if (!live.On)
                {
                    VoiceFlush?.Invoke();
                    if (!string.IsNullOrWhiteSpace(live.Error))
                    {
                        Raise(live.Error.Contains("local", StringComparison.OrdinalIgnoreCase)
                            ? Notice.LiveRefusedByBrain
                            : Notice.Error("live", live.Error));
                    }
                }
                Overlay?.Invoke(e);
                Changed();
                break;
            case LiveTranscript tr:
                if (tr.Role == "user")
                {
                    UserTranscript = tr.Text;
                }
                else
                {
                    AgentTranscript = tr.Text;
                }
                Overlay?.Invoke(e);
                Changed();
                break;
            case LiveActivity act:
                if (act.Interrupted)
                {
                    VoiceFlush?.Invoke();
                }
                Overlay?.Invoke(e);
                break;
            case InputNacked n:
                if (n.Scope == "escape")
                {
                    Confirm = null;
                    VoiceFlush?.Invoke();
                }
                Overlay?.Invoke(e);
                Changed();
                break;
            case EscapePressed or InkDraw or SafetyUpdate:
                Overlay?.Invoke(e);
                break;
            case ClientLog log:
                System.Diagnostics.Debug.WriteLine("freefall session: " + log.Line);
                break;
        }
    }

    StepView? Step(string cmdId) => CurrentTask?.Steps.FirstOrDefault(s => s.CmdId == cmdId);

    void OnCreated(SessionCreated c)
    {
        var baseUrls = _settings.Current.BaseUrls.ToDictionary(kv => kv.Key, kv => kv.Value);
        Recipients = _native.Recipients(c.RawData, _brainUrl ?? _settings.Current.BrainUrl, baseUrls);
        var names = Recipients.Names;
        if (_consent.NeedsYes(names))
        {
            _consentPending = true;
            SetConnection(Connection.Connecting, "Waiting for your yes");
            ConsentNeeded?.Invoke(Consent(names, forLive: false));
        }
        Changed();
    }

    ConsentRequest Consent(IReadOnlyList<string> names, bool forLive)
    {
        var first = _consent.Accepted() is null;
        var newOnes = _consent.New(names);
        return new ConsentRequest(names, newOnes, first, Recipients?.Line ?? "", ConsentStore.Question(names, newOnes, first), forLive);
    }

    /// <summary>The user accepted the recipients the disclosure named.</summary>
    public void AcceptConsent(ConsentRequest request)
    {
        _consent.Accept(request.Recipients);
        if (request.ForLive)
        {
            if (_liveAfterConsent)
            {
                _liveAfterConsent = false;
                SendLiveStart();
            }
            return;
        }
        _consentPending = false;
        if (_opened)
        {
            SetConnection(Connection.Connected, null);
        }
        TryFlush();
    }

    /// <summary>The user said no: nothing is sent, the session closes.</summary>
    public void DeclineConsent(ConsentRequest request)
    {
        if (request.ForLive)
        {
            _liveAfterConsent = false;
            return;
        }
        CloseSession();
        lock (_audioGate)
        {
            _pendingAudio.Clear();
        }
        _pending.Clear();
        if (CurrentTask is { Running: true })
        {
            CurrentTask.State = "stopped";
        }
        _wasConnected = false;
        SetConnection(Connection.Off, "Not sending anything.");
    }

    void OnEnded(HostEnded ended)
    {
        var stopped = ended.StoppedByUser;
        var s = _session;
        _session = null;
        _ready = false;
        _opened = false;
        s?.Dispose();
        if (stopped)
        {
            Confirm = null;
            LiveOn = false;
            Talking = false;
            Label = "Stopped";
            LabelDetail = null;
            if (CurrentTask is { Running: true })
            {
                FinishTask("stopped");
            }
            Raise(Notice.StoppedByUser);
            Overlay?.Invoke(ended);
            // Stopped for good: the next request gets a new session.
            _generation++;
            _ = ConnectAsync();
            return;
        }
        Overlay?.Invoke(ended);
        Lost(ended.Error ?? "the session ended");
    }

    void OnTask(TaskUpdated t)
    {
        if (CurrentTask is null || (CurrentTask.TaskId.Length > 0 && CurrentTask.TaskId != t.TaskId && t.State == "active"))
        {
            if (CurrentTask is { Running: true })
            {
                FinishTask("stopped");
            }
            CurrentTask = new TaskView { Started = _now(), Request = t.Title };
        }
        CurrentTask.TaskId = t.TaskId;
        if (t.Title.Length > 0)
        {
            CurrentTask.Title = t.Title;
        }
        CurrentTask.Notes = [.. t.Notes];
        if (t.State is "active" or "queued")
        {
            CurrentTask.State = t.State;
            if (t.State == "active" && t.Origin != "model" && _settings.Current.MemoryOn && !CurrentTask.Replay)
            {
                _memory.Record(CurrentTask.Request.Length > 0 ? CurrentTask.Request : t.Title);
            }
        }
        else if (t.State is "done" or "stopped")
        {
            FinishTask(t.State);
        }
        Changed();
    }

    void FinishTask(string state)
    {
        if (CurrentTask is null)
        {
            return;
        }
        CurrentTask.State = state;
        CurrentTask.Ended = _now();
        if (!CurrentTask.Replay)
        {
            _history.Add(new HistoryEntry
            {
                TaskId = CurrentTask.TaskId,
                Title = CurrentTask.Title,
                Request = CurrentTask.Request,
                Mode = Mode,
                State = state,
                Started = CurrentTask.Started,
                Ended = CurrentTask.Ended.Value,
                Notes = [.. CurrentTask.Notes],
                Steps = [.. CurrentTask.Steps.Select(s => new HistoryStep
                {
                    CmdId = s.CmdId,
                    Line = s.Line,
                    Ok = s.Status == "ok",
                    Error = s.Error,
                    Via = s.Via,
                    Timings = [.. s.Timings],
                })],
                Answer = Answer,
                Problem = Problem?.Full,
                ConfirmWaitSeconds = CurrentTask.ConfirmWaitSeconds,
            });
        }
        _recent.RemoveAll(r => ReferenceEquals(r, CurrentTask));
        _recent.Insert(0, CurrentTask);
        if (_recent.Count > 5)
        {
            _recent.RemoveRange(5, _recent.Count - 5);
        }
        Changed();
    }

    static readonly string[] RefusedRequest = ["missing_key", "dry_run_only"];

    void OnError(BrainError err)
    {
        if (err.SpeechFallback)
        {
            SpeechFallback?.Invoke(err);
            return;
        }
        Raise(Notice.Error(err.Code, err.Message));
        if (RefusedRequest.Contains(err.Code) && CurrentTask is { Running: true })
        {
            FinishTask("stopped");
        }
        Overlay?.Invoke(err);
    }

    // ------------------------------------------------------------ sending

    void TryFlush()
    {
        _ready = _session is not null && _opened && !_consentPending;
        if (!_ready)
        {
            return;
        }
        if (_settings.Current.MemoryOn && _memory.Context() is { Length: > 0 } memory)
        {
            _session!.Send(SessionCommands.Event("memory.set", new JsonObject { ["text"] = memory }));
        }
        // A recording made while connecting goes before the input.audio.end that ends it.
        lock (_audioGate)
        {
            foreach (var chunk in _pendingAudio)
            {
                _session!.SendAudio(chunk);
            }
            _pendingAudio.Clear();
        }
        foreach (var cmd in _pending)
        {
            _session!.Send(cmd);
        }
        _pending.Clear();
        Changed();
    }

    void Send(string command)
    {
        if (_ready && _session is { } s && s.Send(command))
        {
            return;
        }
        _pending.Add(command);
        if (_session is null)
        {
            _ = ConnectAsync();
        }
    }

    /// <summary>A typed or spoken request.</summary>
    public void Submit(string text, bool spoken = false, bool replay = false)
    {
        text = text.Trim();
        if (text.Length == 0)
        {
            return;
        }
        if (CurrentTask is { Running: true })
        {
            _recent.Insert(0, CurrentTask);
        }
        CurrentTask = new TaskView { Title = text, Request = text, Started = _now(), Replay = replay };
        Answer = null;
        Problem = null;
        Label = "Thinking";
        LabelDetail = null;
        Send(SessionCommands.Text(text, spoken: spoken, replay: replay));
        Changed();
    }

    /// <summary>The Stop button: stops everything, as Esc twice does.</summary>
    public void Stop()
    {
        _pending.Clear();
        if (_session is { } s && _ready)
        {
            s.Send(SessionCommands.Stop());
        }
        else if (CurrentTask is { Running: true })
        {
            FinishTask("stopped");
        }
    }

    /// <summary>Approve a confirmation (Now). Ignored in its first half second.</summary>
    public bool Approve(string confirmId)
    {
        if (Confirm?.Id != confirmId || _now() - Confirm.Asked < ConfirmGuard)
        {
            return false;
        }
        return _session?.Send(SessionCommands.Confirm(confirmId, true)) ?? false;
    }

    public void Deny(string confirmId)
    {
        if (Confirm?.Id == confirmId)
        {
            _session?.Send(SessionCommands.Confirm(confirmId, false));
        }
    }

    /// <summary>The overlay showed (or refused) a draw or point line.</summary>
    public void MarkDone(string cmdId, bool ok, string? error) =>
        _session?.Send(SessionCommands.MarkDone(cmdId, ok, error));

    /// <summary>Insert an answer into the app the user works in (answer.insert, through the safety gate).</summary>
    public void InsertAnswer(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
        {
            return;
        }
        if (text.Length > 2000)
        {
            text = text[..2000];
        }
        Send(SessionCommands.Event("answer.insert", new JsonObject { ["text"] = text }));
    }

    /// <summary>Drawing feedback: cleared, dismissed, moved, paused or resumed.</summary>
    public void SendDrawEvent(string kind, IEnumerable<string>? ids, string by)
    {
        if (!_ready)
        {
            return;
        }
        var data = new JsonObject { ["kind"] = kind, ["by"] = by };
        var list = ids?.Take(32).ToList();
        if (list is { Count: > 0 })
        {
            data["ids"] = new JsonArray([.. list.Select(i => (JsonNode?)JsonValue.Create(i))]);
        }
        _session?.Send(SessionCommands.Event("draw.event", data));
    }

    /// <summary>task.activate, task.dismiss or task.finish.</summary>
    public void TaskAction(string kind, string taskId)
    {
        JsonNode id = long.TryParse(taskId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : taskId;
        Send(SessionCommands.Event(kind, new JsonObject { ["task_id"] = id }));
    }

    // ------------------------------------------------------------ voice

    /// <summary>The company a Live provider streams the microphone to.</summary>
    public static string LiveCompany(string spec) => Providers.ProviderCatalog.VendorOf(spec) switch
    {
        "gemini-live" or "gemini" or "gemini-duplex" => "Google",
        "openai-realtime" or "realtime" or "openai" => "OpenAI",
        "qwen-omni" or "dashscope" => "Alibaba Cloud",
        var other => other,
    };

    public void StartLive()
    {
        var s = _settings.Current;
        if (s.VoiceLocal)
        {
            Raise(Notice.LiveRefusedLocal);
            return;
        }
        var names = (Recipients?.Names ?? []).Append(LiveCompany(s.LiveProvider)).Distinct().ToList();
        if (_consent.NeedsYes(names))
        {
            _liveAfterConsent = true;
            ConsentNeeded?.Invoke(Consent(names, forLive: true));
            return;
        }
        SendLiveStart();
    }

    void SendLiveStart()
    {
        var s = _settings.Current;
        VoiceFlush?.Invoke();
        Send(SessionCommands.Event("live.start", new JsonObject { ["provider"] = s.LiveProvider, ["speak"] = s.LiveSpeak }));
    }

    public void StopLive()
    {
        VoiceFlush?.Invoke();
        if (_ready)
        {
            _session?.Send(SessionCommands.Event("live.stop"));
        }
    }

    /// <summary>Push to talk pressed: stop any spoken reply and start a recording.</summary>
    public void BeginTalk()
    {
        VoiceFlush?.Invoke();
        lock (_audioGate)
        {
            _pendingAudio.Clear();
        }
        Talking = true;
        if (_session is null)
        {
            _ = ConnectAsync();
        }
        Changed();
    }

    /// <summary>Microphone audio (any thread): sent at once when ready, held until then.</summary>
    public void Audio(ReadOnlySpan<byte> pcm)
    {
        if (pcm.IsEmpty)
        {
            return;
        }
        var s = _session;
        if (_ready && s is not null && s.SendAudio(pcm))
        {
            return;
        }
        lock (_audioGate)
        {
            // At most about a minute held while connecting.
            if (_pendingAudio.Count < 1500)
            {
                _pendingAudio.Add(pcm.ToArray());
            }
        }
    }

    /// <summary>Push to talk released: the brain transcribes the recording now.</summary>
    public void EndTalk()
    {
        if (!Talking)
        {
            return;
        }
        Talking = false;
        if (CurrentTask is not { Running: true })
        {
            CurrentTask = new TaskView { Title = "Listening…", Started = _now() };
            Answer = null;
            Problem = null;
        }
        Send(SessionCommands.Event("input.audio.end"));
        Changed();
    }

    public void Dispose()
    {
        CloseSession();
    }
}
