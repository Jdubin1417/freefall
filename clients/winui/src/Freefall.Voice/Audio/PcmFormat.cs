using System.Buffers.Binary;

namespace Freefall.Voice;

/// <summary>How one sample is stored in a device buffer (little endian, interleaved).</summary>
internal enum SampleKind
{
    UInt8,
    Int16,
    /// <summary>Packed 3-byte samples.</summary>
    Int24,
    /// <summary>32-bit integers; a 24-bit microphone in a 32-bit container is MSB aligned, so it reads the same.</summary>
    Int32,
    Float32,
    Float64,
}

/// <summary>An uncompressed device format: rate, channel count and sample encoding.</summary>
internal readonly record struct PcmFormat(int SampleRate, int Channels, SampleKind Kind)
{
    /// <summary>What the session takes: PCM16, 24 kHz, mono.</summary>
    public static readonly PcmFormat Voice = new(24_000, 1, SampleKind.Int16);

    public int BytesPerSample => Kind switch
    {
        SampleKind.UInt8 => 1,
        SampleKind.Int16 => 2,
        SampleKind.Int24 => 3,
        SampleKind.Float64 => 8,
        _ => 4,
    };

    /// <summary>Bytes per frame (one sample on every channel).</summary>
    public int BlockAlign => BytesPerSample * Channels;

    /// <summary>The format for a WAVEFORMATEX(TENSIBLE) description. <paramref name="containerBits"/> is the
    /// storage size of a sample (block align / channels * 8), not the valid bits.</summary>
    /// <exception cref="NotSupportedException">The encoding is not linear PCM or IEEE float.</exception>
    public static PcmFormat Create(int sampleRate, int channels, int containerBits, bool isFloat)
    {
        if (sampleRate <= 0 || channels <= 0)
        {
            throw new NotSupportedException($"A {sampleRate} Hz, {channels} channel format is not usable.");
        }
        var kind = (isFloat, containerBits) switch
        {
            (false, 8) => SampleKind.UInt8,
            (false, 16) => SampleKind.Int16,
            (false, 24) => SampleKind.Int24,
            (false, 32) => SampleKind.Int32,
            (true, 32) => SampleKind.Float32,
            (true, 64) => SampleKind.Float64,
            _ => throw new NotSupportedException($"{containerBits}-bit {(isFloat ? "float" : "integer")} samples are not supported."),
        };
        return new PcmFormat(sampleRate, channels, kind);
    }

    public override string ToString() => $"{SampleRate} Hz, {Channels} ch, {Kind}";
}

/// <summary>Device samples to mono floats in [-1, 1] (channels averaged) and back to PCM16.</summary>
internal static class SampleDecoder
{
    /// <summary>Decodes the whole frames in <paramref name="data"/> into <paramref name="mono"/>
    /// (one value per frame, the average of its channels). Returns the number of frames decoded.</summary>
    public static int ToMono(ReadOnlySpan<byte> data, PcmFormat format, Span<float> mono)
    {
        var block = format.BlockAlign;
        var frames = Math.Min(data.Length / block, mono.Length);
        var channels = format.Channels;
        var size = format.BytesPerSample;
        var scale = 1f / channels;
        for (var f = 0; f < frames; f++)
        {
            var frame = data.Slice(f * block, block);
            float sum = 0;
            for (var c = 0; c < channels; c++)
            {
                sum += Read(frame.Slice(c * size, size), format.Kind);
            }
            mono[f] = channels == 1 ? sum : sum * scale;
        }
        return frames;
    }

    /// <summary>One sample as a float in [-1, 1].</summary>
    public static float Read(ReadOnlySpan<byte> s, SampleKind kind) => kind switch
    {
        SampleKind.UInt8 => (s[0] - 128) / 128f,
        SampleKind.Int16 => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
        SampleKind.Int24 => (s[0] | (s[1] << 8) | ((sbyte)s[2] << 16)) / 8388608f,
        SampleKind.Int32 => (float)(BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648.0),
        SampleKind.Float32 => Sanitize(BinaryPrimitives.ReadSingleLittleEndian(s)),
        SampleKind.Float64 => Sanitize((float)BinaryPrimitives.ReadDoubleLittleEndian(s)),
        _ => 0,
    };

    // A driver handing over NaN or infinity must not poison the resampler's history.
    static float Sanitize(float v) => float.IsFinite(v) ? v : 0;

    /// <summary>A float sample as PCM16 (rounded, clipped). Exact inverse of the Int16 decode.</summary>
    public static short ToPcm16(float v)
    {
        var x = MathF.Round(v * 32768f);
        return x >= 32767f ? (short)32767 : x <= -32768f ? (short)-32768 : (short)x;
    }
}
