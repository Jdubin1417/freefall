using Freefall.Voice;

namespace Freefall.Voice.Tests;

public sealed class ResamplerTests
{
    static float[] Run(StreamingResampler r, float[] input, int piece = int.MaxValue)
    {
        var output = new List<float>();
        for (var i = 0; i < input.Length; i += piece)
        {
            r.Process(input.AsSpan(i, Math.Min(piece, input.Length - i)), output);
        }
        r.Flush(output);
        return [.. output];
    }

    /// <summary>The middle of a signal, away from the filter's start and end transients.</summary>
    static ReadOnlySpan<float> Middle(float[] x, int rate) => x.AsSpan(rate / 10, x.Length - (rate / 5));

    [Theory]
    [InlineData(48_000, 1_000.0)]
    [InlineData(48_000, 3_000.0)]
    [InlineData(44_100, 440.0)]
    [InlineData(44_100, 5_000.0)]
    [InlineData(16_000, 1_000.0)]
    [InlineData(96_000, 2_500.0)]
    [InlineData(22_050, 700.0)]
    public void Sine_keeps_its_frequency_and_amplitude(int rate, double frequency)
    {
        var input = Signals.Sine(rate, rate, frequency, 0.5); // one second
        var output = Run(new StreamingResampler(rate, 24_000), input);

        Assert.Equal((long)Math.Ceiling(rate * 24_000.0 / rate), output.Length);
        var middle = Middle(output, 24_000);
        Assert.InRange(Signals.ZeroCrossingFrequency(middle, 24_000), frequency * 0.99, frequency * 1.01);
        Assert.InRange(Signals.Amplitude(middle, 24_000, frequency), 0.49, 0.51);
    }

    [Theory]
    [InlineData(48_000, 18_000.0)]
    [InlineData(48_000, 14_000.0)]
    [InlineData(44_100, 16_000.0)]
    public void Frequencies_above_the_new_Nyquist_do_not_fold_back(int rate, double frequency)
    {
        var input = Signals.Sine(rate, rate, frequency, 0.5);
        var output = Run(new StreamingResampler(rate, 24_000), input);

        // Without a low-pass, 18 kHz at 24 kHz would come back as 6 kHz at full strength.
        var middle = Middle(output, 24_000);
        var alias = 24_000 - frequency;
        Assert.True(Signals.Amplitude(middle, 24_000, alias) < 0.5 * 0.001, "an alias above -60 dB");
        Assert.True(LevelMeter.Rms(middle) < 0.5 * 0.005);
    }

    [Theory]
    [InlineData(48_000)]
    [InlineData(44_100)]
    [InlineData(16_000)]
    [InlineData(11_025)]
    public void Streaming_in_any_chunks_equals_one_shot(int rate)
    {
        var random = new Random(rate);
        var input = new float[rate / 2];
        for (var i = 0; i < input.Length; i++)
        {
            input[i] = (float)((random.NextDouble() * 2) - 1) * 0.8f;
        }
        var oneShot = Run(new StreamingResampler(rate, 24_000), input);

        var streamed = new List<float>();
        var r = new StreamingResampler(rate, 24_000);
        for (var i = 0; i < input.Length;)
        {
            var n = Math.Min(random.Next(1, 700), input.Length - i);
            r.Process(input.AsSpan(i, n), streamed);
            i += n;
        }
        r.Flush(streamed);

        Assert.Equal(oneShot, streamed);
    }

    [Fact]
    public void Output_length_matches_the_ratio_for_odd_lengths()
    {
        var r = new StreamingResampler(44_100, 24_000);
        var output = Run(r, new float[1_001]);
        Assert.Equal((1_001 * 24_000 + 44_100 - 1) / 44_100, output.Length);
        Assert.Equal(r.OutputLength(1_001), output.Length);
    }

    [Fact]
    public void Same_rate_passes_samples_through()
    {
        var input = Signals.Sine(500, 24_000, 300, 0.7);
        var r = new StreamingResampler(24_000, 24_000);
        Assert.True(r.Passthrough);
        Assert.Equal(input, Run(r, input, piece: 37));
    }

    [Fact]
    public void Silence_stays_silent_and_DC_keeps_its_level()
    {
        Assert.All(Run(new StreamingResampler(48_000, 24_000), new float[4_800]), v => Assert.Equal(0f, v));

        var dc = Enumerable.Repeat(0.25f, 48_000).ToArray();
        var output = Run(new StreamingResampler(48_000, 24_000), dc);
        foreach (var v in Middle(output, 24_000))
        {
            Assert.Equal(0.25f, v, 0.0005f);
        }
    }

    [Fact]
    public void Reset_starts_a_new_stream()
    {
        var input = Signals.Sine(2_000, 48_000, 1_000, 0.5);
        var r = new StreamingResampler(48_000, 24_000);
        var first = Run(r, input);
        Assert.Throws<InvalidOperationException>(() => r.Process(input, []));
        r.Reset();
        Assert.Equal(first, Run(r, input));
    }
}
