using System.Buffers.Binary;
using Freefall.Core.Protocol;
using Freefall.Core.Settings;
using Freefall.Voice;

namespace Freefall.Voice.Tests;

/// <summary>Records what the controller asks of the session, in order.</summary>
sealed class FakeSession : IVoiceSession
{
    readonly object _gate = new();
    readonly List<string> _calls = [];
    readonly List<byte[]> _audio = [];

    public bool LiveOn { get; set; }

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    public IReadOnlyList<byte[]> AudioChunks
    {
        get
        {
            lock (_gate)
            {
                return [.. _audio];
            }
        }
    }

    public int AudioBytes => AudioChunks.Sum(c => c.Length);

    public void BeginTalk()
    {
        Log("BeginTalk");
        VoiceFlush?.Invoke();
    }

    public void Audio(ReadOnlySpan<byte> pcm)
    {
        lock (_gate)
        {
            _calls.Add("Audio");
            _audio.Add(pcm.ToArray());
        }
    }

    public void EndTalk() => Log("EndTalk");

    public void StartLive() => Log("StartLive");

    public void StopLive()
    {
        Log("StopLive");
        VoiceFlush?.Invoke();
    }

    public void Submit(string text, bool spoken) => Log($"Submit:{text}:{spoken}");

    void Log(string call)
    {
        lock (_gate)
        {
            _calls.Add(call);
        }
    }

    public void SetLive(bool on)
    {
        LiveOn = on;
        StateChanged?.Invoke();
    }

    public void RaiseVoice(byte[] pcm) => VoiceReceived?.Invoke(pcm);

    public void RaiseFlush() => VoiceFlush?.Invoke();

    public void RaiseFallback() => SpeechFallback?.Invoke(new BrainError("audio", "could not transcribe", true));

    public void RaiseSay(string text) => SayReceived?.Invoke(text);

    public event Action<byte[]>? VoiceReceived;

    public event Action? VoiceFlush;

    public event Action<BrainError>? SpeechFallback;

    public event Action<string>? SayReceived;

    public event Action? StateChanged;
}

sealed class FakeMicrophoneFactory : IMicrophoneFactory
{
    public List<(string? Device, bool EchoCancel)> Opens { get; } = [];

    public List<FakeMicrophone> Opened { get; } = [];

    public FakeMicrophone? Last => Opened.Count > 0 ? Opened[^1] : null;

    public PcmFormat Format { get; set; } = new(48_000, 2, SampleKind.Float32);

    /// <summary>Thrown by the next Open.</summary>
    public Exception? OpenThrows { get; set; }

    /// <summary>Thrown by the next microphone's Start.</summary>
    public Exception? StartThrows { get; set; }

    public IMicrophone Open(string? deviceId, bool echoCancel)
    {
        Opens.Add((deviceId, echoCancel));
        if (OpenThrows is { } e)
        {
            OpenThrows = null;
            throw e;
        }
        var mic = new FakeMicrophone(Format, StartThrows);
        StartThrows = null;
        Opened.Add(mic);
        return mic;
    }
}

sealed class FakeMicrophone(PcmFormat format, Exception? startThrows) : IMicrophone
{
    MicDataHandler? _handler;
    Action<Exception>? _failed;

    public PcmFormat Format => format;

    public bool Started { get; private set; }

    public bool Disposed { get; private set; }

    public void Start(Func<PcmFormat, MicDataHandler> bind, Action<Exception> failed)
    {
        if (startThrows is not null)
        {
            throw startThrows;
        }
        _handler = bind(format);
        _failed = failed;
        Started = true;
    }

    /// <summary>One device buffer (ignored once closed, as a real device stops calling).</summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        if (Started && !Disposed)
        {
            _handler!(data);
        }
    }

    /// <summary><paramref name="seconds"/> of a sine in this microphone's format, in 10 ms buffers.</summary>
    public void FeedSine(double seconds, double frequency = 440, double amplitude = 0.5)
    {
        var frames = (int)(format.SampleRate * seconds);
        var data = Signals.Encode(Signals.Sine(frames, format.SampleRate, frequency, amplitude), format);
        var piece = format.SampleRate / 100 * format.BlockAlign;
        for (var i = 0; i < data.Length; i += piece)
        {
            Feed(data.AsSpan(i, Math.Min(piece, data.Length - i)));
        }
    }

    public void Fail(Exception e) => _failed!(e);

    public void Dispose() => Disposed = true;
}

sealed class FakePlayer : IVoicePlayer
{
    public List<byte[]> Enqueued { get; } = [];

    public int Flushes { get; private set; }

    public bool Disposed { get; private set; }

    public void Enqueue(byte[] pcm)
    {
        lock (Enqueued)
        {
            Enqueued.Add(pcm);
        }
    }

    public void Flush() => Flushes++;

    public void Dispose() => Disposed = true;
}

sealed class FakeTranscriber : ITranscriber
{
    public Func<byte[], string?, string> Answer { get; set; } = (_, _) => "";

    public List<(byte[] Pcm, string? Language)> Requests { get; } = [];

    public string Transcribe(byte[] pcm, string? language, CancellationToken cancel)
    {
        Requests.Add((pcm, language));
        return Answer(pcm, language);
    }
}

sealed class FakeSpeaker : ISpeaker
{
    public List<(string Text, string? Voice, int Rate)> Spoken { get; } = [];

    public int Cancels { get; private set; }

    public bool Disposed { get; private set; }

    public void Speak(string text, string? voice, int rate) => Spoken.Add((text, voice, rate));

    public void Cancel() => Cancels++;

    public void Dispose() => Disposed = true;
}

/// <summary>Runs device work at once.</summary>
sealed class InlineAudioThread : IAudioThread
{
    public void Post(Action work) => work();
}

/// <summary>Holds device work until <see cref="RunAll"/> (to see what happens in between).</summary>
sealed class QueuedAudioThread : IAudioThread
{
    readonly Queue<Action> _queue = new();

    public int Pending => _queue.Count;

    public void Post(Action work) => _queue.Enqueue(work);

    public void RunAll()
    {
        while (_queue.TryDequeue(out var work))
        {
            work();
        }
    }
}

/// <summary>A clock and timers that move only when told.</summary>
sealed class ManualTime : TimeProvider
{
    readonly List<ManualTimer> _timers = [];
    long _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _now;

    public int ActiveTimers => _timers.Count(t => t.Due is not null);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var t = new ManualTimer(this, callback, state);
        _timers.Add(t);
        t.Change(dueTime, period);
        return t;
    }

    /// <summary>Moves the clock, firing every timer that falls due on the way, in order.</summary>
    public void Advance(TimeSpan by)
    {
        var end = _now + by.Ticks;
        while (true)
        {
            var next = _timers.Where(t => t.Due is { } d && d <= end).OrderBy(t => t.Due).FirstOrDefault();
            if (next is null)
            {
                break;
            }
            _now = Math.Max(_now, next.Due!.Value);
            next.Fire();
        }
        _now = end;
    }

    sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
    {
        TimeSpan _period;

        public long? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _period = period;
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime.Ticks;
            return true;
        }

        public void Fire()
        {
            Due = _period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan ? Due + _period.Ticks : null;
            callback(state);
        }

        public void Dispose()
        {
            Due = null;
            owner._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Test signals and their encodings.</summary>
static class Signals
{
    public static float[] Sine(int frames, int rate, double frequency, double amplitude)
    {
        var s = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            s[i] = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * i / rate));
        }
        return s;
    }

    /// <summary>Mono samples on every channel of <paramref name="f"/>.</summary>
    public static byte[] Encode(float[] mono, PcmFormat f)
    {
        var data = new byte[mono.Length * f.BlockAlign];
        for (var i = 0; i < mono.Length; i++)
        {
            for (var c = 0; c < f.Channels; c++)
            {
                Write(data.AsSpan((i * f.BlockAlign) + (c * f.BytesPerSample), f.BytesPerSample), mono[i], f.Kind);
            }
        }
        return data;
    }

    public static void Write(Span<byte> d, float v, SampleKind kind)
    {
        switch (kind)
        {
            case SampleKind.UInt8:
                d[0] = (byte)Math.Clamp((int)Math.Round((v * 128) + 128), 0, 255);
                break;
            case SampleKind.Int16:
                BinaryPrimitives.WriteInt16LittleEndian(d, (short)Math.Clamp(Math.Round(v * 32768), short.MinValue, short.MaxValue));
                break;
            case SampleKind.Int24:
                var x = (int)Math.Clamp(Math.Round(v * 8388608.0), -8388608, 8388607);
                d[0] = (byte)x;
                d[1] = (byte)(x >> 8);
                d[2] = (byte)(x >> 16);
                break;
            case SampleKind.Int32:
                BinaryPrimitives.WriteInt32LittleEndian(d, (int)Math.Clamp(Math.Round(v * 2147483648.0), int.MinValue, int.MaxValue));
                break;
            case SampleKind.Float32:
                BinaryPrimitives.WriteSingleLittleEndian(d, v);
                break;
            case SampleKind.Float64:
                BinaryPrimitives.WriteDoubleLittleEndian(d, v);
                break;
        }
    }

    public static short[] Pcm16(IEnumerable<byte[]> chunks)
    {
        var bytes = chunks.SelectMany(c => c).ToArray();
        var s = new short[bytes.Length / 2];
        for (var i = 0; i < s.Length; i++)
        {
            s[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 2));
        }
        return s;
    }

    /// <summary>The amplitude of <paramref name="frequency"/> in <paramref name="x"/> (Goertzel, rectangular window).</summary>
    public static double Amplitude(ReadOnlySpan<float> x, int rate, double frequency)
    {
        double re = 0, im = 0;
        for (var i = 0; i < x.Length; i++)
        {
            var a = 2 * Math.PI * frequency * i / rate;
            re += x[i] * Math.Cos(a);
            im -= x[i] * Math.Sin(a);
        }
        return 2 * Math.Sqrt((re * re) + (im * im)) / x.Length;
    }

    /// <summary>The strongest frequency, by zero crossings (for a clean sine).</summary>
    public static double ZeroCrossingFrequency(ReadOnlySpan<float> x, int rate)
    {
        var crossings = 0;
        for (var i = 1; i < x.Length; i++)
        {
            if ((x[i - 1] < 0) != (x[i] < 0))
            {
                crossings++;
            }
        }
        return crossings / 2.0 * rate / x.Length;
    }
}

/// <summary>A settings file of its own, under the test output folder.</summary>
sealed class TempSettings : IDisposable
{
    public TempSettings()
    {
        Folder = Path.Combine(AppContext.BaseDirectory, "voice-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        Store = new SettingsStore(Path.Combine(Folder, "settings.json"));
    }

    public string Folder { get; }

    public SettingsStore Store { get; }

    public string File(string name) => Path.Combine(Folder, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
