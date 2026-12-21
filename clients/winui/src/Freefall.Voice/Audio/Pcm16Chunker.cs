namespace Freefall.Voice;

/// <summary>A span of PCM16 24 kHz mono audio; valid only during the call.</summary>
internal delegate void PcmChunkHandler(ReadOnlySpan<byte> pcm);

/// <summary>
/// Collects PCM16 bytes and hands them on in fixed chunks (40 ms at 24 kHz:
/// 960 samples, 1920 bytes); <see cref="Flush"/> hands on the partial tail.
/// Not thread-safe.
/// </summary>
internal sealed class Pcm16Chunker
{
    public const int DefaultChunkBytes = 1920;

    readonly byte[] _pending;
    readonly PcmChunkHandler _sink;
    int _count;

    public Pcm16Chunker(PcmChunkHandler sink, int chunkBytes = DefaultChunkBytes)
    {
        if (chunkBytes <= 0 || chunkBytes % 2 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkBytes), "A chunk is a positive whole number of PCM16 samples.");
        }
        _pending = new byte[chunkBytes];
        _sink = sink;
    }

    public int ChunkBytes => _pending.Length;

    /// <summary>Bytes waiting for a full chunk.</summary>
    public int Pending => _count;

    public void Push(ReadOnlySpan<byte> pcm)
    {
        while (!pcm.IsEmpty)
        {
            var n = Math.Min(pcm.Length, _pending.Length - _count);
            pcm[..n].CopyTo(_pending.AsSpan(_count));
            _count += n;
            pcm = pcm[n..];
            if (_count == _pending.Length)
            {
                _count = 0;
                _sink(_pending);
            }
        }
    }

    /// <summary>Hands on the partial chunk, if any.</summary>
    public void Flush()
    {
        if (_count == 0)
        {
            return;
        }
        var n = _count;
        _count = 0;
        _sink(_pending.AsSpan(0, n));
    }
}
