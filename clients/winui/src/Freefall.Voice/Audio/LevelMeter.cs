namespace Freefall.Voice;

/// <summary>The microphone level the listening UI shows: RMS in dBFS, -50..0 dB mapped to 0..1.</summary>
internal static class LevelMeter
{
    public const double FloorDb = -50;

    /// <summary>Below this a smoothed level shows as silence.</summary>
    public const float Epsilon = 0.005f;

    public static double Rms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return 0;
        }
        double sum = 0;
        foreach (var v in samples)
        {
            sum += (double)v * v;
        }
        return Math.Sqrt(sum / samples.Length);
    }

    public static float FromRms(double rms)
    {
        if (!(rms > 0))
        {
            return 0;
        }
        var db = 20 * Math.Log10(rms);
        return (float)Math.Clamp((db - FloorDb) / -FloorDb, 0, 1);
    }

    public static float Level(ReadOnlySpan<float> samples) => FromRms(Rms(samples));

    /// <summary>One step towards <paramref name="target"/>: quick to rise, slower to fall.</summary>
    public static float Smooth(float current, float target)
    {
        var k = target > current ? 0.6f : 0.25f;
        var next = current + ((target - current) * k);
        return next < Epsilon ? 0 : Math.Clamp(next, 0, 1);
    }
}

/// <summary>
/// Notices when microphone callbacks stop while capturing (a stalled driver, a
/// Bluetooth headset that dropped its microphone). Any audio counts, silence
/// included: only missing callbacks are a stall. Times come from the caller.
/// </summary>
internal sealed class StallDetector
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(1.5);

    TimeSpan _started;

    public StallDetector(TimeSpan? timeout = null)
    {
        Timeout = timeout ?? DefaultTimeout;
    }

    public TimeSpan Timeout { get; }

    public bool Active { get; private set; }

    public void Start(TimeSpan now)
    {
        _started = now;
        Active = true;
    }

    public void Stop() => Active = false;

    /// <summary>True while no audio arrived for <see cref="Timeout"/> since capture started or the
    /// last callback (<paramref name="lastAudio"/>; null when none came yet).</summary>
    public bool Stalled(TimeSpan? lastAudio, TimeSpan now)
    {
        if (!Active)
        {
            return false;
        }
        var since = lastAudio is { } last && last > _started ? last : _started;
        return now - since >= Timeout;
    }
}

/// <summary>
/// The last push-to-talk recording (PCM16 24 kHz mono), kept on this PC for the
/// on-device fallback. At most two minutes, as the brain's own cap. Thread-safe.
/// </summary>
internal sealed class UtteranceBuffer
{
    public const int DefaultMaxBytes = 120 * 24_000 * 2;

    readonly object _gate = new();
    readonly int _max;
    byte[] _data = new byte[64 * 1024];
    int _length;

    public UtteranceBuffer(int maxBytes = DefaultMaxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _max = maxBytes;
    }

    public int Length
    {
        get
        {
            lock (_gate)
            {
                return _length;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _length = 0;
            if (_data.Length > 1024 * 1024)
            {
                _data = new byte[64 * 1024];
            }
        }
    }

    /// <summary>Appends what fits under the cap; the rest is dropped.</summary>
    public void Append(ReadOnlySpan<byte> pcm)
    {
        lock (_gate)
        {
            var n = Math.Min(pcm.Length, _max - _length);
            n -= n & 1;
            if (n <= 0)
            {
                return;
            }
            if (_length + n > _data.Length)
            {
                Array.Resize(ref _data, Math.Min(_max, Math.Max(_data.Length * 2, _length + n)));
            }
            pcm[..n].CopyTo(_data.AsSpan(_length));
            _length += n;
        }
    }

    public byte[] Snapshot()
    {
        lock (_gate)
        {
            return _data.AsSpan(0, _length).ToArray();
        }
    }
}
