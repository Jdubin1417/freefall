using System.Buffers.Binary;
using Freefall.Voice;

namespace Freefall.Voice.Tests;

public sealed class PcmTests
{
    [Theory]
    [InlineData((int)SampleKind.UInt8, 0.02f)]
    [InlineData((int)SampleKind.Int16, 0.0001f)]
    [InlineData((int)SampleKind.Int24, 0.000001f)]
    [InlineData((int)SampleKind.Int32, 0.000001f)]
    [InlineData((int)SampleKind.Float32, 0f)]
    [InlineData((int)SampleKind.Float64, 0f)]
    public void Every_sample_kind_decodes_to_the_same_float(int kind, float tolerance)
    {
        var f = new PcmFormat(48_000, 1, (SampleKind)kind);
        float[] values = [0f, 0.5f, -0.5f, 0.999f, -1f, 0.123456f];
        var data = Signals.Encode(values, f);
        var mono = new float[values.Length];

        Assert.Equal(values.Length, SampleDecoder.ToMono(data, f, mono));
        for (var i = 0; i < values.Length; i++)
        {
            Assert.Equal(values[i], mono[i], tolerance);
        }
    }

    [Fact]
    public void Int24_sign_extends_and_reads_little_endian()
    {
        Assert.Equal(-1f, SampleDecoder.Read([0x00, 0x00, 0x80], SampleKind.Int24));
        Assert.Equal(8388607f / 8388608f, SampleDecoder.Read([0xFF, 0xFF, 0x7F], SampleKind.Int24));
        Assert.Equal(-1f / 8388608f, SampleDecoder.Read([0xFF, 0xFF, 0xFF], SampleKind.Int24));
        Assert.Equal(0x010203 / 8388608f, SampleDecoder.Read([0x03, 0x02, 0x01], SampleKind.Int24));
    }

    [Fact]
    public void Float_NaN_and_infinity_read_as_silence()
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(bytes, float.NaN);
        Assert.Equal(0f, SampleDecoder.Read(bytes, SampleKind.Float32));
        BinaryPrimitives.WriteSingleLittleEndian(bytes, float.PositiveInfinity);
        Assert.Equal(0f, SampleDecoder.Read(bytes, SampleKind.Float32));
    }

    [Fact]
    public void Channels_are_averaged_to_mono()
    {
        var f = new PcmFormat(48_000, 2, SampleKind.Int16);
        var data = new byte[8];
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(0), 16384);  // L 0.5
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(2), 0);      // R 0
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(4), -8192);  // L -0.25
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(6), -8192);  // R -0.25
        var mono = new float[2];

        Assert.Equal(2, SampleDecoder.ToMono(data, f, mono));
        Assert.Equal(0.25f, mono[0]);
        Assert.Equal(-0.25f, mono[1]);

        var six = new PcmFormat(48_000, 6, SampleKind.Float32);
        var frame = Signals.Encode([0.3f], six);
        Assert.Equal(1, SampleDecoder.ToMono(frame, six, mono));
        Assert.Equal(0.3f, mono[0], 0.00001f);
    }

    [Fact]
    public void Pcm16_rounds_clips_and_inverts_the_decode()
    {
        Assert.Equal(32767, SampleDecoder.ToPcm16(1.5f));
        Assert.Equal(-32768, SampleDecoder.ToPcm16(-2f));
        Assert.Equal(0, SampleDecoder.ToPcm16(0.00001f));
        for (int s = short.MinValue; s <= short.MaxValue; s += 7)
        {
            Assert.Equal((short)s, SampleDecoder.ToPcm16(s / 32768f));
        }
    }

    [Theory]
    [InlineData(16, false, (int)SampleKind.Int16)]
    [InlineData(24, false, (int)SampleKind.Int24)]
    [InlineData(32, false, (int)SampleKind.Int32)]
    [InlineData(32, true, (int)SampleKind.Float32)]
    [InlineData(64, true, (int)SampleKind.Float64)]
    [InlineData(8, false, (int)SampleKind.UInt8)]
    public void Formats_map_from_container_bits(int bits, bool isFloat, int kind)
    {
        var f = PcmFormat.Create(44_100, 2, bits, isFloat);
        Assert.Equal((SampleKind)kind, f.Kind);
        Assert.Equal(bits / 8 * 2, f.BlockAlign);
    }

    [Fact]
    public void Unusable_formats_are_refused()
    {
        Assert.Throws<NotSupportedException>(() => PcmFormat.Create(48_000, 2, 16, isFloat: true));
        Assert.Throws<NotSupportedException>(() => PcmFormat.Create(48_000, 0, 16, isFloat: false));
        Assert.Throws<NotSupportedException>(() => PcmFormat.Create(0, 1, 16, isFloat: false));
    }

    [Fact]
    public void Chunker_hands_on_whole_chunks_then_the_tail()
    {
        var chunks = new List<byte[]>();
        var c = new Pcm16Chunker(pcm => chunks.Add(pcm.ToArray()));
        var data = Enumerable.Range(0, 5_000).Select(i => (byte)i).ToArray();

        c.Push(data.AsSpan(0, 700));
        c.Push(data.AsSpan(700, 2_000));
        c.Push(data.AsSpan(2_700, 2_300));
        Assert.Equal(new[] { 1_920, 1_920 }, chunks.Select(x => x.Length));
        Assert.Equal(1_160, c.Pending);

        c.Flush();
        c.Flush();
        Assert.Equal(new[] { 1_920, 1_920, 1_160 }, chunks.Select(x => x.Length));
        Assert.Equal(data, chunks.SelectMany(x => x));
    }

    [Fact]
    public void Chunker_refuses_odd_sizes()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Pcm16Chunker(_ => { }, 1_001));
    }

    [Fact]
    public void Pipeline_turns_48k_float_stereo_into_40ms_chunks_of_24k_pcm16()
    {
        var format = new PcmFormat(48_000, 2, SampleKind.Float32);
        var chunks = new List<byte[]>();
        var record = new UtteranceBuffer();
        var p = new CapturePipeline(format, pcm => chunks.Add(pcm.ToArray()), record);
        var data = Signals.Encode(Signals.Sine(48_000, 48_000, 1_000, 0.5), format);

        // Uneven buffers, one of them splitting a frame.
        var offsets = new[] { 0, 3_840, 3_843, 20_000, 200_001, data.Length };
        for (var i = 0; i + 1 < offsets.Length; i++)
        {
            p.Push(data.AsSpan(offsets[i], offsets[i + 1] - offsets[i]));
        }
        p.Finish();
        Assert.Null(p.Push(data.AsSpan(0, 3_840)));

        Assert.All(chunks.SkipLast(1), c => Assert.Equal(1_920, c.Length));
        Assert.Equal(24_000 * 2, chunks.Sum(c => c.Length));
        var samples = Signals.Pcm16(chunks).Select(s => s / 32768f).ToArray();
        var middle = samples.AsSpan(2_400, 19_200);
        Assert.InRange(Signals.Amplitude(middle, 24_000, 1_000), 0.49, 0.51);
        Assert.Equal(chunks.SelectMany(c => c).ToArray(), record.Snapshot());
    }

    [Fact]
    public void Pipeline_reports_the_level_of_each_buffer()
    {
        var format = new PcmFormat(24_000, 1, SampleKind.Int16);
        var p = new CapturePipeline(format, _ => { });

        Assert.Equal(0f, p.Push(new byte[960]));
        var loud = p.Push(Signals.Encode(Signals.Sine(480, 24_000, 500, 0.9), format));
        Assert.InRange(loud!.Value, 0.9f, 1f);
        Assert.Null(p.Push([1]));
    }

    [Fact]
    public void Level_maps_minus_50_to_0_dBFS_onto_0_to_1()
    {
        Assert.Equal(0f, LevelMeter.FromRms(0));
        Assert.Equal(1f, LevelMeter.FromRms(1));
        Assert.Equal(0.6f, LevelMeter.FromRms(Math.Pow(10, -20 / 20.0)), 0.001f);
        Assert.Equal(0f, LevelMeter.FromRms(Math.Pow(10, -60 / 20.0)));
        Assert.Equal(1f, LevelMeter.FromRms(2));
        Assert.Equal(0.5, LevelMeter.Rms(Enumerable.Repeat(0.5f, 10).ToArray()), 6);
    }

    [Fact]
    public void Smoothing_rises_fast_and_falls_slowly_to_zero()
    {
        var up = LevelMeter.Smooth(0, 1);
        Assert.Equal(0.6f, up, 0.0001f);
        var down = LevelMeter.Smooth(1, 0);
        Assert.Equal(0.75f, down, 0.0001f);
        var level = 1f;
        var steps = 0;
        while (level > 0 && steps < 100)
        {
            level = LevelMeter.Smooth(level, 0);
            steps++;
        }
        Assert.Equal(0f, level);
        Assert.InRange(steps, 5, 30);
    }

    [Fact]
    public void Stall_detector_warns_after_one_and_a_half_seconds_without_audio()
    {
        var d = new StallDetector();
        var t0 = TimeSpan.FromSeconds(10);
        Assert.False(d.Stalled(null, t0 + TimeSpan.FromSeconds(5)));

        d.Start(t0);
        Assert.False(d.Stalled(null, t0 + TimeSpan.FromSeconds(1.4)));
        Assert.True(d.Stalled(null, t0 + TimeSpan.FromSeconds(1.5)));

        var audio = t0 + TimeSpan.FromSeconds(1.6);
        Assert.False(d.Stalled(audio, audio + TimeSpan.FromSeconds(0.1)));
        Assert.False(d.Stalled(audio, audio + TimeSpan.FromSeconds(1.49)));
        Assert.True(d.Stalled(audio, audio + TimeSpan.FromSeconds(1.5)));

        // Audio from before this capture does not count.
        d.Start(t0 + TimeSpan.FromSeconds(20));
        Assert.True(d.Stalled(audio, t0 + TimeSpan.FromSeconds(21.5)));

        d.Stop();
        Assert.False(d.Stalled(null, t0 + TimeSpan.FromSeconds(100)));
    }

    [Fact]
    public void Utterance_keeps_at_most_its_cap()
    {
        var u = new UtteranceBuffer(maxBytes: 10);
        u.Append([1, 2, 3, 4]);
        u.Append([5, 6, 7, 8, 9, 10, 11, 12]);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, u.Snapshot());
        u.Clear();
        Assert.Empty(u.Snapshot());
        Assert.Equal(120 * 24_000 * 2, UtteranceBuffer.DefaultMaxBytes);
    }
}
