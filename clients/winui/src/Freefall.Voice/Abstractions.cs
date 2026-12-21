using Freefall.Core.Protocol;
using Freefall.Core.Session;

namespace Freefall.Voice;

/// <summary>Microphone data in the device's format; valid only during the call (capture thread).</summary>
internal delegate void MicDataHandler(ReadOnlySpan<byte> data);

/// <summary>The members of <see cref="SessionController"/> voice uses (a fake in tests).</summary>
internal interface IVoiceSession
{
    bool LiveOn { get; }

    void BeginTalk();

    /// <summary>PCM16 24 kHz mono; any thread.</summary>
    void Audio(ReadOnlySpan<byte> pcm);

    void EndTalk();

    void StartLive();

    void StopLive();

    void Submit(string text, bool spoken);

    /// <summary>Agent voice on the session's thread.</summary>
    event Action<byte[]>? VoiceReceived;

    event Action? VoiceFlush;

    event Action<BrainError>? SpeechFallback;

    event Action<string>? SayReceived;

    event Action? StateChanged;
}

/// <summary><see cref="SessionController"/> as an <see cref="IVoiceSession"/>.</summary>
internal sealed class SessionVoiceAdapter(SessionController session) : IVoiceSession
{
    public bool LiveOn => session.LiveOn;

    public void BeginTalk() => session.BeginTalk();

    public void Audio(ReadOnlySpan<byte> pcm) => session.Audio(pcm);

    public void EndTalk() => session.EndTalk();

    public void StartLive() => session.StartLive();

    public void StopLive() => session.StopLive();

    public void Submit(string text, bool spoken) => session.Submit(text, spoken: spoken);

    public event Action<byte[]>? VoiceReceived
    {
        add => session.VoiceReceived += value;
        remove => session.VoiceReceived -= value;
    }

    public event Action? VoiceFlush
    {
        add => session.VoiceFlush += value;
        remove => session.VoiceFlush -= value;
    }

    public event Action<BrainError>? SpeechFallback
    {
        add => session.SpeechFallback += value;
        remove => session.SpeechFallback -= value;
    }

    public event Action<string>? SayReceived
    {
        add => session.SayReceived += value;
        remove => session.SayReceived -= value;
    }

    public event Action? StateChanged
    {
        add => session.StateChanged += value;
        remove => session.StateChanged -= value;
    }
}

/// <summary>Opens microphones. Called on the audio thread.</summary>
internal interface IMicrophoneFactory
{
    /// <summary>The microphone with <paramref name="deviceId"/>, or the default one when it is empty or gone.
    /// <paramref name="echoCancel"/>: prefer the communications pipeline (echo cancellation) for Live.</summary>
    /// <exception cref="MicrophoneException">No microphone.</exception>
    IMicrophone Open(string? deviceId, bool echoCancel);
}

/// <summary>An open (not yet started) microphone. Start, Dispose: audio thread.</summary>
internal interface IMicrophone : IDisposable
{
    /// <summary>Starts capture. <paramref name="bind"/> gets the capture format before any data
    /// and returns the handler for it (capture thread); <paramref name="failed"/> reports a
    /// capture that ended on its own (device removed). Throws when the device cannot start.</summary>
    void Start(Func<PcmFormat, MicDataHandler> bind, Action<Exception> failed);
}

/// <summary>Plays agent voice (PCM16 24 kHz mono). Thread-safe.</summary>
internal interface IVoicePlayer : IDisposable
{
    void Enqueue(byte[] pcm);

    /// <summary>Drops everything queued, at once.</summary>
    void Flush();
}

/// <summary>On-device speech to text.</summary>
internal interface ITranscriber
{
    /// <summary>PCM16 24 kHz mono to text ("" when nothing was recognized). Blocking; any thread.</summary>
    /// <exception cref="SpeechNotInstalledException">No recognizer is installed.</exception>
    string Transcribe(byte[] pcm, string? language, CancellationToken cancel);
}

/// <summary>Reads text aloud. UI thread.</summary>
internal interface ISpeaker : IDisposable
{
    /// <summary>Queues <paramref name="text"/> after anything still speaking.
    /// <paramref name="rate"/>: SAPI's -10..10.</summary>
    void Speak(string text, string? voice, int rate);

    /// <summary>Stops now and drops everything queued.</summary>
    void Cancel();
}

/// <summary>Where device work runs, in order (one MTA thread; inline in tests).</summary>
internal interface IAudioThread
{
    void Post(Action work);
}
