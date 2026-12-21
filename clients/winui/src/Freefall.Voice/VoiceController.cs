using System.Diagnostics;
using Freefall.Core.Protocol;
using Freefall.Core.Session;
using Freefall.Core.Settings;

namespace Freefall.Voice;

/// <summary>
/// The app's voice: push to talk and Live microphone streaming into the
/// session, the agent's voice out of the speakers, the on-device speech
/// fallback and spoken replies.
/// <para>Threads: the public members, <see cref="Changed"/> and every state
/// change run on the UI thread. Devices are opened and closed on one audio
/// thread (in order, never blocking the UI); microphone buffers are converted
/// and sent to the session on WASAPI's capture thread; agent voice is queued
/// from the session's thread; on-device transcription runs on the thread pool.</para>
/// </summary>
public sealed class VoiceController : IDisposable
{
    /// <summary>A push-to-talk recording stops by itself after this long (the brain's own cap).</summary>
    public static readonly TimeSpan MaxTalk = TimeSpan.FromMinutes(2);

    /// <summary>How often the level meter and the stall check update (about 15 Hz).</summary>
    internal static readonly TimeSpan TickPeriod = TimeSpan.FromMilliseconds(66);

    /// <summary>Less than this (0.2 s) is not worth transcribing.</summary>
    internal const int MinFallbackBytes = 24_000 * 2 / 5;

    const long NoAudioYet = long.MinValue;

    enum MicMode
    {
        Off,
        Talk,
        Live,
    }

    sealed class Capture(int id, MicMode mode)
    {
        public int Id { get; } = id;
        public MicMode Mode { get; } = mode;
        public IMicrophone? Mic { get; set; }
        public CapturePipeline? Pipeline { get; set; }
    }

    readonly IVoiceSession _session;
    readonly SettingsStore _settings;
    readonly Action<Action> _ui;
    readonly IAudioThread _audio;
    readonly IMicrophoneFactory _microphones;
    readonly IVoicePlayer _player;
    readonly ITranscriber _transcriber;
    readonly ISpeaker _speaker;
    readonly TimeProvider _time;
    readonly Action<Action> _background;
    readonly IDisposable? _ownedThread;
    readonly UtteranceBuffer _utterance = new();
    readonly StallDetector _stall = new();
    readonly CancellationTokenSource _cancel = new();
    readonly long _epoch;

    // UI thread.
    MicMode _mode;
    bool _listening;
    float _level;
    float _shownLevel;
    string? _problem;
    bool _speakReplies;
    TimeSpan _talkStarted;
    /// <summary>Bumped by every recording: a late fallback result for an older one is dropped.</summary>
    int _talkGeneration;
    /// <summary>A recording is closing; EndTalk follows its last audio.</summary>
    bool _ending;
    /// <summary>The talk key went down again while the last recording was closing.</summary>
    bool _downQueued;
    bool _liveOn;
    ITimer? _timer;
    volatile bool _disposed;

    // Audio thread.
    Capture? _capture;

    // Any thread.
    int _captureId;
    long _lastAudio = NoAudioYet;
    int _peakBits;

    /// <param name="session">The app's session.</param>
    /// <param name="settings">Settings > Voice.</param>
    /// <param name="postToUi">Runs an action on the UI thread (the controller is created there).</param>
    public VoiceController(SessionController session, SettingsStore settings, Action<Action> postToUi)
        : this(new SessionVoiceAdapter(session), settings, postToUi, new AudioThread())
    {
    }

    VoiceController(IVoiceSession session, SettingsStore settings, Action<Action> postToUi, AudioThread audio)
        : this(
            session,
            settings,
            postToUi,
            audio,
            new WasapiMicrophoneFactory(),
            new WasapiVoicePlayer(audio, TimeProvider.System),
            new SapiTranscriber(),
            new SapiSpeaker(),
            TimeProvider.System,
            background: null,
            ownedThread: audio)
    {
    }

    /// <summary>For tests: every device and thread supplied. Takes ownership of
    /// <paramref name="player"/>, <paramref name="speaker"/> and <paramref name="ownedThread"/>.</summary>
    internal VoiceController(
        IVoiceSession session,
        SettingsStore settings,
        Action<Action> postToUi,
        IAudioThread audio,
        IMicrophoneFactory microphones,
        IVoicePlayer player,
        ITranscriber transcriber,
        ISpeaker speaker,
        TimeProvider time,
        Action<Action>? background = null,
        IDisposable? ownedThread = null)
    {
        _session = session;
        _settings = settings;
        _ui = postToUi;
        _audio = audio;
        _microphones = microphones;
        _player = player;
        _transcriber = transcriber;
        _speaker = speaker;
        _time = time;
        _background = background ?? (work => _ = Task.Run(work));
        _ownedThread = ownedThread;
        _epoch = time.GetTimestamp();
        _liveOn = session.LiveOn;
        _speakReplies = settings.Current.SpeakReplies;
        session.VoiceReceived += OnVoice;
        session.VoiceFlush += OnFlush;
        session.SpeechFallback += OnFallback;
        session.SayReceived += OnSay;
        session.StateChanged += OnState;
        settings.Changed += OnSettings;
    }

    /// <summary>The microphone is open (push to talk held, or Live on).</summary>
    public bool Listening => _listening;

    /// <summary>Microphone level, 0..1, smoothed.</summary>
    public float MicLevel => _level;

    /// <summary>Why the microphone or the on-device speech did not work, in plain words; null when fine.</summary>
    public string? MicProblem => _problem;

    /// <summary><see cref="Listening"/>, <see cref="MicLevel"/> or <see cref="MicProblem"/> changed (UI thread).</summary>
    public event Action? Changed;

    /// <summary>Active microphones (endpoint ID, name) for Settings > Voice.</summary>
    public static IReadOnlyList<(string Id, string Name)> Microphones() => WasapiMicrophoneFactory.List();

    /// <summary>Installed reply voices for Settings > Voice.</summary>
    public static IReadOnlyList<string> SystemVoices() => SapiSpeaker.InstalledVoices();

    TimeSpan Now => _time.GetElapsedTime(_epoch);

    // ------------------------------------------------------------ push to talk

    /// <summary>The talk key went down: stop any spoken reply and start a recording.
    /// Repeats while held are ignored, and so is the key while Live is on.</summary>
    public void TalkDown()
    {
        if (_disposed || _mode != MicMode.Off || _liveOn || _session.LiveOn)
        {
            return;
        }
        _speaker.Cancel();
        _player.Flush();
        if (_ending)
        {
            _downQueued = true;
            return;
        }
        BeginTalk();
    }

    /// <summary>The talk key came up: close the microphone, send the last audio, then end the recording.</summary>
    public void TalkUp()
    {
        if (_disposed)
        {
            return;
        }
        if (_downQueued)
        {
            _downQueued = false;
            return;
        }
        if (_mode == MicMode.Talk)
        {
            EndTalk();
        }
    }

    void BeginTalk()
    {
        _talkGeneration++;
        // The last recording is gone now, even if the microphone never opens for this one.
        _utterance.Clear();
        _mode = MicMode.Talk;
        _talkStarted = Now;
        _session.BeginTalk();
        StartCapture(MicMode.Talk);
    }

    void EndTalk()
    {
        _mode = MicMode.Off;
        _ending = true;
        StopCapture(AfterTalk);
    }

    /// <summary>The recording's last audio is with the session.</summary>
    void AfterTalk()
    {
        _ending = false;
        if (_disposed)
        {
            return;
        }
        _session.EndTalk();
        if (_liveOn)
        {
            // Live came on during the recording.
            _downQueued = false;
            if (_mode == MicMode.Off)
            {
                _mode = MicMode.Live;
                StartCapture(MicMode.Live);
            }
        }
        else if (_downQueued)
        {
            _downQueued = false;
            BeginTalk();
        }
    }

    // ------------------------------------------------------------ Live

    /// <summary>Start Live (the microphone opens once the session says Live is on), or stop it.</summary>
    public void ToggleLive()
    {
        if (_disposed)
        {
            return;
        }
        if (_liveOn || _session.LiveOn || _mode == MicMode.Live)
        {
            if (_mode == MicMode.Live)
            {
                _mode = MicMode.Off;
                StopCapture(null);
            }
            _session.StopLive();
            return;
        }
        _session.StartLive();
        OnState();
    }

    void OnState()
    {
        if (_disposed)
        {
            return;
        }
        var on = _session.LiveOn;
        if (on == _liveOn)
        {
            return;
        }
        _liveOn = on;
        if (on)
        {
            _speaker.Cancel();
            _downQueued = false;
            // During a recording, AfterTalk opens Live's microphone.
            if (_mode == MicMode.Off && !_ending)
            {
                _mode = MicMode.Live;
                StartCapture(MicMode.Live);
            }
        }
        else if (_mode == MicMode.Live)
        {
            _mode = MicMode.Off;
            StopCapture(null);
        }
    }

    // ------------------------------------------------------------ microphone

    void StartCapture(MicMode mode)
    {
        var id = Interlocked.Increment(ref _captureId);
        var device = _settings.Current.MicDevice;
        Interlocked.Exchange(ref _lastAudio, NoAudioYet);
        Interlocked.Exchange(ref _peakBits, 0);
        _listening = true;
        _problem = null;
        _stall.Start(Now);
        StartTimer();
        RaiseChanged();
        _audio.Post(() => Open(id, mode, device));
    }

    void StopCapture(Action? then)
    {
        Interlocked.Increment(ref _captureId);
        _listening = false;
        _stall.Stop();
        if (_problem == VoiceText.NoAudio)
        {
            _problem = null;
        }
        RaiseChanged();
        _audio.Post(() =>
        {
            try
            {
                Close(flush: true);
            }
            finally
            {
                if (then is not null)
                {
                    _ui(then);
                }
            }
        });
    }

    /// <summary>Audio thread.</summary>
    void Open(int id, MicMode mode, string device)
    {
        if (_disposed || Volatile.Read(ref _captureId) != id)
        {
            return;
        }
        Close(flush: true);
        var c = new Capture(id, mode);
        try
        {
            c.Mic = _microphones.Open(device, echoCancel: mode == MicMode.Live);
            _capture = c;
            c.Mic.Start(format => Bind(c, format), e => OnMicFailed(c, e));
        }
        catch (Exception e) when (!MicErrors.IsFatal(e))
        {
            if (ReferenceEquals(_capture, c))
            {
                _capture = null;
            }
            c.Pipeline?.Abandon();
            if (c.Mic is { } mic)
            {
                Wasapi.Quietly(mic.Dispose);
            }
            Debug.WriteLine($"freefall voice: microphone did not open: {e}");
            var text = MicErrors.Describe(e);
            _ui(() => OnCaptureFailed(id, text));
        }
    }

    /// <summary>Audio thread: the capture format is known; a pipeline for it.</summary>
    MicDataHandler Bind(Capture c, PcmFormat format)
    {
        c.Pipeline?.Abandon();
        var pipeline = new CapturePipeline(format, pcm => _session.Audio(pcm), c.Mode == MicMode.Talk ? _utterance : null);
        c.Pipeline = pipeline;
        return data => OnData(pipeline, data);
    }

    /// <summary>Capture thread.</summary>
    void OnData(CapturePipeline pipeline, ReadOnlySpan<byte> data)
    {
        Interlocked.Exchange(ref _lastAudio, _time.GetTimestamp());
        if (pipeline.Push(data) is not float level)
        {
            return;
        }
        var current = Volatile.Read(ref _peakBits);
        while (level > BitConverter.Int32BitsToSingle(current))
        {
            var seen = Interlocked.CompareExchange(ref _peakBits, BitConverter.SingleToInt32Bits(level), current);
            if (seen == current)
            {
                break;
            }
            current = seen;
        }
    }

    /// <summary>Capture thread: the device went away mid-capture.</summary>
    void OnMicFailed(Capture c, Exception e)
    {
        Debug.WriteLine($"freefall voice: microphone stopped: {e}");
        var text = MicErrors.Describe(e);
        _audio.Post(() =>
        {
            if (ReferenceEquals(_capture, c))
            {
                Close(flush: true);
            }
        });
        _ui(() => OnCaptureFailed(c.Id, text));
    }

    void OnCaptureFailed(int id, string text)
    {
        if (_disposed || Volatile.Read(ref _captureId) != id)
        {
            return;
        }
        // The mode stays: releasing the talk key still ends the recording.
        _listening = false;
        _stall.Stop();
        _problem = text;
        RaiseChanged();
    }

    /// <summary>Audio thread. After the microphone is closed no more audio arrives; then
    /// the converted tail goes to the session (or nowhere, when the app is closing).</summary>
    void Close(bool flush)
    {
        var c = _capture;
        _capture = null;
        if (c is null)
        {
            return;
        }
        if (c.Mic is { } mic)
        {
            Wasapi.Quietly(mic.Dispose);
        }
        if (flush)
        {
            c.Pipeline?.Finish();
        }
        else
        {
            c.Pipeline?.Abandon();
        }
    }

    // ------------------------------------------------------------ level, stalls, the two-minute cap

    void StartTimer() => _timer ??= _time.CreateTimer(_ => _ui(Tick), null, TickPeriod, TickPeriod);

    void StopTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }

    internal void Tick()
    {
        if (_disposed)
        {
            return;
        }
        var now = Now;
        if (_mode == MicMode.Talk && now - _talkStarted >= MaxTalk)
        {
            EndTalk();
        }
        var changed = false;
        if (_listening)
        {
            var last = Interlocked.Read(ref _lastAudio);
            var stalled = _stall.Stalled(last == NoAudioYet ? null : _time.GetElapsedTime(_epoch, last), now);
            if (stalled && _problem is null)
            {
                _problem = VoiceText.NoAudio;
                changed = true;
            }
            else if (!stalled && _problem == VoiceText.NoAudio)
            {
                _problem = null;
                changed = true;
            }
        }
        var peak = BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref _peakBits, 0));
        var next = LevelMeter.Smooth(_level, _listening ? peak : 0);
        if (next != _level)
        {
            _level = next;
            // Small moves are kept but not announced; reaching silence always is.
            if (Math.Abs(next - _shownLevel) >= LevelMeter.Epsilon || next == 0)
            {
                _shownLevel = next;
                changed = true;
            }
        }
        if (changed)
        {
            RaiseChanged();
        }
        if (!_listening && _level == 0 && _mode != MicMode.Talk)
        {
            StopTimer();
        }
    }

    // ------------------------------------------------------------ on-device fallback

    void OnFallback(BrainError error)
    {
        // A newer recording has replaced the one the brain could not transcribe.
        if (_disposed || _mode == MicMode.Talk || _ending)
        {
            return;
        }
        var generation = _talkGeneration;
        var pcm = _utterance.Snapshot();
        if (pcm.Length < MinFallbackBytes)
        {
            SetProblem(VoiceText.CouldNotHear);
            return;
        }
        var language = _settings.Current.SttLanguage;
        var cancel = _cancel.Token;
        _background(() =>
        {
            string? text = null;
            string? problem = null;
            try
            {
                text = _transcriber.Transcribe(pcm, language, cancel);
            }
            catch (SpeechNotInstalledException)
            {
                problem = VoiceText.SpeechNotInstalled;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e) when (!MicErrors.IsFatal(e))
            {
                Debug.WriteLine($"freefall voice: on-device speech failed ({error.Code}): {e}");
                problem = VoiceText.CouldNotHear;
            }
            _ui(() => FinishFallback(generation, text, problem));
        });
    }

    void FinishFallback(int generation, string? text, string? problem)
    {
        if (_disposed || generation != _talkGeneration)
        {
            return;
        }
        text = text?.Trim();
        if (problem is null && !string.IsNullOrEmpty(text))
        {
            _session.Submit(text, spoken: true);
            return;
        }
        SetProblem(problem ?? VoiceText.CouldNotHear);
    }

    // ------------------------------------------------------------ voice out

    /// <summary>Reads <paramref name="text"/> with the reply voice and speed in Settings (the Test button).</summary>
    public void Speak(string text)
    {
        if (_disposed)
        {
            return;
        }
        var s = _settings.Current;
        _speaker.Cancel();
        _speaker.Speak(text, s.VoiceName, SpeechRate.ToSapi(s.VoiceRate));
    }

    void OnSay(string text)
    {
        if (_disposed)
        {
            return;
        }
        var s = _settings.Current;
        // Not over the user's own recording, and not in Live (which has its own voice).
        if (!s.SpeakReplies || _liveOn || _mode != MicMode.Off)
        {
            return;
        }
        _speaker.Speak(text, s.VoiceName, SpeechRate.ToSapi(s.VoiceRate));
    }

    void OnFlush()
    {
        if (_disposed)
        {
            return;
        }
        _player.Flush();
        _speaker.Cancel();
    }

    /// <summary>Session thread.</summary>
    void OnVoice(byte[] pcm)
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            _player.Enqueue(pcm);
        }
        catch (Exception e) when (!MicErrors.IsFatal(e))
        {
            Debug.WriteLine($"freefall voice: could not queue agent voice: {e}");
        }
    }

    /// <summary>Any thread. Turning spoken replies off silences one being read; the microphone
    /// choice is read when the next capture starts.</summary>
    void OnSettings(AppSettings s) => _ui(() =>
    {
        if (_disposed)
        {
            return;
        }
        if (_speakReplies && !s.SpeakReplies)
        {
            _speaker.Cancel();
        }
        _speakReplies = s.SpeakReplies;
    });

    void SetProblem(string? text)
    {
        if (_problem != text)
        {
            _problem = text;
            RaiseChanged();
        }
    }

    void RaiseChanged() => Changed?.Invoke();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _session.VoiceReceived -= OnVoice;
        _session.VoiceFlush -= OnFlush;
        _session.SpeechFallback -= OnFallback;
        _session.SayReceived -= OnSay;
        _session.StateChanged -= OnState;
        _settings.Changed -= OnSettings;
        _cancel.Cancel();
        StopTimer();
        Interlocked.Increment(ref _captureId);
        _listening = false;
        _mode = MicMode.Off;
        _audio.Post(() => Close(flush: false));
        _player.Dispose();
        _speaker.Dispose();
        _ownedThread?.Dispose();
        _cancel.Dispose();
    }
}
