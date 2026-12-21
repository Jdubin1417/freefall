namespace Freefall.Voice;

/// <summary>
/// A streaming band-limited resampler for mono float audio: a Kaiser-windowed
/// sinc (16 zero crossings each side) evaluated at the exact rational phase of
/// every output sample, so any rate pair works (48 kHz, 44.1 kHz, 16 kHz, 96 kHz,
/// ... to 24 kHz). When it lowers the rate the low-pass sits below the new
/// Nyquist frequency, so nothing above it folds back into the speech band.
/// Feeding the same input in any chunking gives bit-identical output.
/// Not thread-safe.
/// </summary>
internal sealed class StreamingResampler
{
    const int ZeroCrossings = 16;
    const double KaiserBeta = 8.0;
    /// <summary>Passband edge as a fraction of the lower Nyquist frequency.</summary>
    const double Rolloff = 0.92;
    const int MaxCachedPhases = 1024;

    readonly int _up;
    readonly int _down;
    readonly double _cutoff;
    readonly int _half;
    readonly double[]?[]? _phases;
    readonly double[] _scratch;

    float[] _buffer;
    int _count;
    /// <summary>Absolute input index of <c>_buffer[0]</c> (negative at first: the zeros before the start).</summary>
    long _bufferStart;
    /// <summary>Input index at or before the next output's position.</summary>
    long _center;
    /// <summary>The next output's position past <c>_center</c>, in 1/<c>_up</c> input samples.</summary>
    int _phase;
    long _inputCount;
    long _outputCount;
    bool _flushed;

    public StreamingResampler(int inputRate, int outputRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputRate);
        InputRate = inputRate;
        OutputRate = outputRate;
        var g = Gcd(inputRate, outputRate);
        _up = outputRate / g;
        _down = inputRate / g;
        // Cycles per input sample.
        _cutoff = 0.5 * Math.Min(1.0, (double)outputRate / inputRate) * Rolloff;
        _half = (int)Math.Ceiling(ZeroCrossings / (2 * _cutoff));
        _scratch = new double[2 * _half];
        if (_up <= MaxCachedPhases)
        {
            _phases = new double[_up][];
        }
        _buffer = new float[Math.Max(4096, 4 * _half)];
        Reset();
    }

    public int InputRate { get; }

    public int OutputRate { get; }

    /// <summary>Same rate in and out: samples are copied unchanged.</summary>
    public bool Passthrough => _up == _down;

    /// <summary>Taps each side of an output sample (the filter's look-ahead, in input samples).</summary>
    internal int HalfLength => _half;

    /// <summary>Starts a new stream.</summary>
    public void Reset()
    {
        // K - 1 zeros stand for the silence before the first sample.
        Array.Clear(_buffer);
        _count = _half - 1;
        _bufferStart = -(_half - 1);
        _center = 0;
        _phase = 0;
        _inputCount = 0;
        _outputCount = 0;
        _flushed = false;
    }

    /// <summary>The number of outputs a stream of <paramref name="inputCount"/> samples produces in all.</summary>
    public long OutputLength(long inputCount) => (inputCount * _up + _down - 1) / _down;

    /// <summary>Resamples <paramref name="input"/>, appending every output sample whose filter
    /// window is complete. The rest follow on later calls or <see cref="Flush"/>.</summary>
    public void Process(ReadOnlySpan<float> input, List<float> output)
    {
        if (_flushed)
        {
            throw new InvalidOperationException("The stream was flushed; Reset it first.");
        }
        if (input.IsEmpty)
        {
            return;
        }
        _inputCount += input.Length;
        if (Passthrough)
        {
            foreach (var v in input)
            {
                output.Add(v);
            }
            _outputCount += input.Length;
            return;
        }
        Append(input);
        Produce(output, long.MaxValue);
        Compact(onlyIfLarge: true);
    }

    /// <summary>Ends the stream: the last outputs, computed with silence after the final sample.</summary>
    public void Flush(List<float> output)
    {
        if (_flushed)
        {
            return;
        }
        _flushed = true;
        if (Passthrough)
        {
            return;
        }
        Span<float> zeros = stackalloc float[Math.Min(_half + 1, 256)];
        zeros.Clear();
        var pad = _half + 1;
        while (pad > 0)
        {
            var n = Math.Min(pad, zeros.Length);
            Append(zeros[..n]);
            pad -= n;
        }
        Produce(output, OutputLength(_inputCount));
    }

    void Append(ReadOnlySpan<float> input)
    {
        if (_count + input.Length > _buffer.Length)
        {
            Compact(onlyIfLarge: false);
        }
        if (_count + input.Length > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _count + input.Length));
        }
        input.CopyTo(_buffer.AsSpan(_count));
        _count += input.Length;
    }

    void Produce(List<float> output, long limit)
    {
        var taps = 2 * _half;
        while (_outputCount < limit)
        {
            // Output position: _center + _phase / _up. Window: _center - K + 1 .. _center + K.
            var first = _center - _half + 1;
            if (_center + _half >= _bufferStart + _count)
            {
                break;
            }
            var c = Coefficients(_phase);
            var x = _buffer.AsSpan((int)(first - _bufferStart), taps);
            double acc = 0;
            for (var j = 0; j < taps; j++)
            {
                acc += x[j] * c[j];
            }
            output.Add((float)acc);
            _outputCount++;
            _phase += _down;
            _center += _phase / _up;
            _phase %= _up;
        }
    }

    /// <summary>Drops input no future output reads (everything before the next window).</summary>
    void Compact(bool onlyIfLarge)
    {
        var keepFrom = _center - _half + 1;
        var drop = (int)Math.Min(keepFrom - _bufferStart, _count);
        if (drop <= 0 || (onlyIfLarge && drop < _buffer.Length / 2))
        {
            return;
        }
        Array.Copy(_buffer, drop, _buffer, 0, _count - drop);
        _count -= drop;
        _bufferStart += drop;
    }

    /// <summary>Filter taps for an output <paramref name="phase"/>/<c>_up</c> of a sample past the window's center.</summary>
    ReadOnlySpan<double> Coefficients(int phase)
    {
        if (_phases is not null)
        {
            return _phases[phase] ??= Compute(phase, new double[2 * _half]);
        }
        return Compute(phase, _scratch);
    }

    double[] Compute(int phase, double[] taps)
    {
        var frac = (double)phase / _up;
        double sum = 0;
        for (var i = 0; i < taps.Length; i++)
        {
            // Distance in input samples from the output position to tap i.
            var t = i - _half + 1 - frac;
            var v = 2 * _cutoff * Sinc(2 * _cutoff * t) * Kaiser(t / _half);
            taps[i] = v;
            sum += v;
        }
        // Unity gain at DC for every phase (no ripple from truncating the kernel).
        for (var i = 0; i < taps.Length; i++)
        {
            taps[i] /= sum;
        }
        return taps;
    }

    static double Sinc(double x) => Math.Abs(x) < 1e-12 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);

    static double Kaiser(double x)
    {
        if (Math.Abs(x) >= 1)
        {
            return 0;
        }
        return BesselI0(KaiserBeta * Math.Sqrt(1 - (x * x))) / BesselI0(KaiserBeta);
    }

    static double BesselI0(double x)
    {
        double sum = 1, term = 1;
        var half = x / 2;
        for (var k = 1; k < 64; k++)
        {
            term *= half / k;
            var t2 = term * term;
            sum += t2;
            if (t2 < sum * 1e-17)
            {
                break;
            }
        }
        return sum;
    }

    static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }
        return a;
    }
}
