using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Freefall.Voice;

/// <summary>Opens WASAPI microphones: the one chosen in Settings > Voice, else the default
/// communications microphone, else the default one.</summary>
internal sealed class WasapiMicrophoneFactory : IMicrophoneFactory
{
    public IMicrophone Open(string? deviceId, bool echoCancel)
    {
        var id = Resolve(deviceId) ?? throw new MicrophoneException(VoiceText.NoMicrophone);
        return new WasapiMicrophone(id, echoCancel);
    }

    /// <summary>The endpoint ID to capture from, or null when there is no microphone.</summary>
    static string? Resolve(string? deviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            try
            {
                using var chosen = enumerator.GetDevice(deviceId);
                if (chosen.State == DeviceState.Active && chosen.DataFlow == DataFlow.Capture)
                {
                    return chosen.ID;
                }
            }
            catch (Exception e) when (Wasapi.IsDeviceError(e))
            {
                // Gone since Settings listed it: the default one.
            }
        }
        foreach (var role in (ReadOnlySpan<Role>)[Role.Communications, Role.Console])
        {
            if (enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, role, out var device) && device is not null)
            {
                using (device)
                {
                    return device.ID;
                }
            }
        }
        return null;
    }

    /// <summary>Active microphones: endpoint ID and friendly name.</summary>
    public static IReadOnlyList<(string Id, string Name)> List()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var list = new List<(string Id, string Name)>();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    list.Add((device.ID, device.FriendlyName));
                }
            }
            return list;
        }
        catch (Exception e) when (Wasapi.IsDeviceError(e))
        {
            Debug.WriteLine($"freefall voice: could not list microphones: {e.Message}");
            return [];
        }
    }
}

/// <summary>
/// One microphone, captured in shared mode in the device's own mix format.
/// For Live it first asks for the communications pipeline (Windows echo
/// cancellation, noise suppression and gain control where the device has
/// them) so the agent's voice from the speakers is not sent back; when the
/// device refuses, and for push to talk, plain capture. Callbacks run on
/// WASAPI's capture thread and never throw.
/// </summary>
internal sealed class WasapiMicrophone(string deviceId, bool echoCancel) : IMicrophone
{
    const int BufferMs = 20;

    WasapiRecorder? _recorder;
    MMDevice? _device;
    byte[] _silence = [];
    volatile bool _stopping;
    bool _disposed;

    /// <summary>Which capture path is running: none, communications or shared.</summary>
    public string Mode { get; private set; } = "none";

    public PcmFormat? Format { get; private set; }

    public void Start(Func<PcmFormat, MicDataHandler> bind, Action<Exception> failed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (echoCancel)
        {
            try
            {
                Attempt(communications: true, bind, failed);
                return;
            }
            catch (Exception e) when (Wasapi.IsDeviceError(e) && !Wasapi.IsAccessDenied(e))
            {
                Debug.WriteLine($"freefall voice: no communications capture ({e.Message}); plain capture");
                Release();
            }
        }
        Attempt(communications: false, bind, failed);
    }

    void Attempt(bool communications, Func<PcmFormat, MicDataHandler> bind, Action<Exception> failed)
    {
        using (var enumerator = new MMDeviceEnumerator())
        {
            _device = enumerator.GetDevice(deviceId);
        }
        var builder = new WasapiRecorderBuilder()
            .WithDevice(_device)
            .WithSharedMode()
            .WithEventSync()
            .WithBufferLength(BufferMs);
        if (communications)
        {
            builder = builder.WithCommunicationsMode();
        }
        var recorder = builder.Build();
        _recorder = recorder;
        var format = Wasapi.Format(recorder.WaveFormat);
        var handler = bind(format);
        recorder.DataAvailable += (buffer, flags, _, _) =>
        {
            if ((flags & AudioClientBufferFlags.Silent) != 0)
            {
                // WASAPI says: read this packet as silence.
                if (_silence.Length < buffer.Length)
                {
                    _silence = new byte[buffer.Length];
                }
                Deliver(handler, _silence.AsSpan(0, buffer.Length));
            }
            else
            {
                Deliver(handler, buffer);
            }
        };
        recorder.RecordingStopped += (_, e) =>
        {
            // A recorder given up on for the plain path is not this microphone's failure.
            if (ReferenceEquals(_recorder, recorder))
            {
                Stopped(failed, e.Exception);
            }
        };
        recorder.StartRecording();
        Format = format;
        Mode = communications ? "communications" : "shared";
    }

    static void Deliver(MicDataHandler handler, ReadOnlySpan<byte> data)
    {
        try
        {
            handler(data);
        }
        catch (Exception e) when (!MicErrors.IsFatal(e))
        {
            Debug.WriteLine($"freefall voice: microphone handler failed: {e}");
        }
    }

    void Stopped(Action<Exception> failed, Exception? error)
    {
        if (error is null || _stopping)
        {
            return;
        }
        try
        {
            failed(error);
        }
        catch (Exception e) when (!MicErrors.IsFatal(e))
        {
            Debug.WriteLine($"freefall voice: microphone failure handler failed: {e}");
        }
    }

    void Release()
    {
        var recorder = _recorder;
        _recorder = null;
        if (recorder is not null)
        {
            Wasapi.Quietly(recorder.StopRecording);
            Wasapi.Quietly(recorder.Dispose);
        }
        var device = _device;
        _device = null;
        if (device is not null)
        {
            Wasapi.Quietly(device.Dispose);
        }
    }

    /// <summary>Stops capture and releases the device (audio thread, never the capture thread).</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _stopping = true;
        Release();
    }
}

/// <summary>Agent voice: PCM16 24 kHz mono through a buffer into shared-mode WASAPI output
/// (the audio engine converts the rate), started on the first audio and closed after a few idle seconds.</summary>
internal sealed class WasapiVoicePlayer : IVoicePlayer
{
    static readonly TimeSpan IdleClose = TimeSpan.FromSeconds(5);
    static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(2);
    const int LatencyMs = 60;

    readonly IAudioThread _audio;
    readonly TimeProvider _time;
    readonly BufferedWaveProvider _buffer;
    // Audio thread only.
    WasapiPlayer? _out;
    ITimer? _idle;
    long _failedAt = long.MinValue;
    // Any thread.
    long _lastAudio;
    int _startQueued;
    volatile bool _playing;
    volatile bool _disposed;

    public WasapiVoicePlayer(IAudioThread audio, TimeProvider time)
    {
        _audio = audio;
        _time = time;
        _buffer = new BufferedWaveProvider(new WaveFormat(24_000, 16, 1), TimeSpan.FromMinutes(2))
        {
            DiscardOnBufferOverflow = true,
            ReadFully = true,
        };
    }

    /// <summary>Audio queued and not yet played.</summary>
    public TimeSpan Buffered => _buffer.BufferedDuration;

    public bool Playing => _playing;

    public void Enqueue(byte[] pcm)
    {
        var n = pcm.Length & ~1;
        if (_disposed || n == 0)
        {
            return;
        }
        _buffer.AddSamples(pcm, 0, n);
        Interlocked.Exchange(ref _lastAudio, _time.GetTimestamp());
        if (!_playing && Interlocked.Exchange(ref _startQueued, 1) == 0)
        {
            _audio.Post(Start);
        }
    }

    public void Flush() => _buffer.ClearBuffer();

    void Start()
    {
        Volatile.Write(ref _startQueued, 0);
        if (_disposed || _out is not null)
        {
            return;
        }
        if (_failedAt != long.MinValue && _time.GetElapsedTime(_failedAt) < RetryAfterFailure)
        {
            // No output a moment ago: drop this rather than retry for every chunk.
            _buffer.ClearBuffer();
            return;
        }
        WasapiPlayer? output = null;
        try
        {
            output = new WasapiPlayerBuilder()
                .WithSharedMode()
                .WithEventSync()
                .WithLatency(LatencyMs)
                .Build();
            output.PlaybackStopped += OnStopped;
            output.Init(_buffer);
            output.Play();
            _out = output;
            _playing = true;
            _failedAt = long.MinValue;
            _idle ??= _time.CreateTimer(_ => _audio.Post(CheckIdle), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
        catch (Exception e) when (Wasapi.IsDeviceError(e))
        {
            Debug.WriteLine($"freefall voice: no voice output: {e.Message}");
            if (output is not null)
            {
                output.PlaybackStopped -= OnStopped;
                Wasapi.Quietly(output.Dispose);
            }
            _failedAt = _time.GetTimestamp();
            _buffer.ClearBuffer();
        }
    }

    void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is null)
        {
            return;
        }
        Debug.WriteLine($"freefall voice: voice output stopped: {e.Exception.Message}");
        _audio.Post(() =>
        {
            if (ReferenceEquals(sender, _out))
            {
                Close();
            }
        });
    }

    void CheckIdle()
    {
        if (_out is null || _buffer.BufferedBytes > 0 || _time.GetElapsedTime(Interlocked.Read(ref _lastAudio)) < IdleClose)
        {
            return;
        }
        Close();
        // Audio that came in while closing.
        if (_buffer.BufferedBytes > 0)
        {
            Start();
        }
    }

    void Close()
    {
        _playing = false;
        _idle?.Dispose();
        _idle = null;
        var output = _out;
        _out = null;
        if (output is not null)
        {
            output.PlaybackStopped -= OnStopped;
            Wasapi.Quietly(output.Dispose);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _buffer.ClearBuffer();
        _audio.Post(Close);
    }
}

/// <summary>WASAPI helpers.</summary>
internal static class Wasapi
{
    const int EAccessDenied = unchecked((int)0x80070005);

    static readonly Guid PcmSubtype = new("00000001-0000-0010-8000-00aa00389b71");
    static readonly Guid FloatSubtype = new("00000003-0000-0010-8000-00aa00389b71");

    /// <summary>The device's capture format as a <see cref="PcmFormat"/>.</summary>
    /// <exception cref="NotSupportedException">Not linear PCM or IEEE float.</exception>
    public static PcmFormat Format(WaveFormat? f)
    {
        if (f is null || f.Channels <= 0)
        {
            throw new NotSupportedException("The microphone reported no audio format.");
        }
        var container = f.BlockAlign / f.Channels * 8;
        var isFloat = f.Encoding switch
        {
            WaveFormatEncoding.Pcm => false,
            WaveFormatEncoding.IeeeFloat => true,
            WaveFormatEncoding.Extensible when f is WaveFormatExtensible x && x.SubFormat == PcmSubtype => false,
            WaveFormatEncoding.Extensible when f is WaveFormatExtensible x && x.SubFormat == FloatSubtype => true,
            // The shared-mode mix format is 32-bit float on every Windows release since Vista.
            WaveFormatEncoding.Extensible when f is not WaveFormatExtensible => container == 32,
            _ => throw new NotSupportedException($"The microphone delivers {f.Encoding} audio."),
        };
        return PcmFormat.Create(f.SampleRate, f.Channels, container, isFloat);
    }

    /// <summary>What a device call throws when the device is missing, busy, refused or broken
    /// (CoreAudioException is a COMException).</summary>
    public static bool IsDeviceError(Exception e) =>
        e is ExternalException
            or UnauthorizedAccessException
            or InvalidOperationException
            or NotSupportedException
            or ArgumentException
            or InvalidCastException
            or MicrophoneException
            or TimeoutException;

    public static bool IsAccessDenied(Exception e) => e is UnauthorizedAccessException || e.HResult == EAccessDenied;

    /// <summary>Teardown that must not throw (a removed device fails its own Stop).</summary>
    public static void Quietly(Action dispose)
    {
        try
        {
            dispose();
        }
        catch (Exception e) when (!MicErrors.IsFatal(e))
        {
            Debug.WriteLine($"freefall voice: teardown failed: {e.Message}");
        }
    }
}
