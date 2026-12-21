using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Freefall.Voice;

/// <summary>
/// Microphone buffers in the device's own format to what the session takes:
/// whole frames decoded, channels averaged to mono, resampled to 24 kHz,
/// rounded to PCM16 and cut into 40 ms chunks for <c>SessionController.Audio</c>.
/// Push to talk also keeps a copy of the converted audio for the on-device
/// fallback. <see cref="Push"/> runs on the capture thread, <see cref="Finish"/>
/// on another: both take the pipeline's lock, and nothing is accepted after Finish.
/// </summary>
internal sealed class CapturePipeline
{
    readonly object _gate = new();
    readonly PcmFormat _format;
    readonly StreamingResampler _resampler;
    readonly Pcm16Chunker _chunker;
    readonly UtteranceBuffer? _record;
    readonly byte[] _carry;
    readonly List<float> _resampled = [];
    int _carryCount;
    float[] _mono = new float[4096];
    byte[] _pcm = new byte[8192];
    bool _finished;

    public CapturePipeline(PcmFormat input, PcmChunkHandler sink, UtteranceBuffer? record = null, int chunkBytes = Pcm16Chunker.DefaultChunkBytes)
    {
        _format = input;
        _resampler = new StreamingResampler(input.SampleRate, PcmFormat.Voice.SampleRate);
        _chunker = new Pcm16Chunker(sink, chunkBytes);
        _record = record;
        _carry = new byte[input.BlockAlign];
    }

    public PcmFormat Format => _format;

    public bool Finished
    {
        get
        {
            lock (_gate)
            {
                return _finished;
            }
        }
    }

    /// <summary>Converts one device buffer. Returns the level (0..1) of the audio it produced,
    /// or null when it produced none (or the pipeline is finished).</summary>
    public float? Push(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (_finished || data.IsEmpty)
            {
                return null;
            }
            var block = _format.BlockAlign;
            var frames = (_carryCount + data.Length) / block;
            EnsureMono(frames);
            var decoded = 0;
            if (_carryCount > 0)
            {
                // A frame split across two buffers (WASAPI does not do this, but a driver might).
                var take = Math.Min(block - _carryCount, data.Length);
                data[..take].CopyTo(_carry.AsSpan(_carryCount));
                _carryCount += take;
                data = data[take..];
                if (_carryCount < block)
                {
                    return null;
                }
                decoded += SampleDecoder.ToMono(_carry, _format, _mono);
                _carryCount = 0;
            }
            var whole = data.Length / block * block;
            decoded += SampleDecoder.ToMono(data[..whole], _format, _mono.AsSpan(decoded));
            var rest = data[whole..];
            rest.CopyTo(_carry);
            _carryCount = rest.Length;

            _resampled.Clear();
            _resampler.Process(_mono.AsSpan(0, decoded), _resampled);
            return Emit();
        }
    }

    /// <summary>Hands on the resampler's last samples and the partial chunk; later pushes are ignored.</summary>
    public void Finish()
    {
        lock (_gate)
        {
            if (_finished)
            {
                return;
            }
            _finished = true;
            _resampled.Clear();
            _resampler.Flush(_resampled);
            Emit();
            _chunker.Flush();
        }
    }

    /// <summary>Stops without handing on anything else (the app is closing).</summary>
    public void Abandon()
    {
        lock (_gate)
        {
            _finished = true;
        }
    }

    float? Emit()
    {
        var samples = CollectionsMarshal.AsSpan(_resampled);
        if (samples.IsEmpty)
        {
            return null;
        }
        var bytes = samples.Length * 2;
        if (_pcm.Length < bytes)
        {
            _pcm = new byte[Math.Max(bytes, _pcm.Length * 2)];
        }
        var pcm = _pcm.AsSpan(0, bytes);
        for (var i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm[(i * 2)..], SampleDecoder.ToPcm16(samples[i]));
        }
        _record?.Append(pcm);
        _chunker.Push(pcm);
        return LevelMeter.Level(samples);
    }

    void EnsureMono(int frames)
    {
        if (_mono.Length < frames)
        {
            _mono = new float[Math.Max(frames, _mono.Length * 2)];
        }
    }
}
