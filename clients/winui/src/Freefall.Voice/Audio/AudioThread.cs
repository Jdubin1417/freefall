using System.Collections.Concurrent;
using System.Diagnostics;

namespace Freefall.Voice;

/// <summary>
/// One background MTA thread that runs device work in the order it was posted:
/// opening and closing the microphone and the voice output. WASAPI objects are
/// created here (no UI apartment, no synchronization context), so their own
/// threads raise their events directly and closing never waits on the UI thread.
/// </summary>
internal sealed class AudioThread : IAudioThread, IDisposable
{
    readonly BlockingCollection<Action> _queue = [];
    readonly Thread _thread;
    int _disposed;

    public AudioThread(string name = "Freefall audio")
    {
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public bool IsCurrent => Thread.CurrentThread == _thread;

    public void Post(Action work)
    {
        try
        {
            _queue.Add(work);
        }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException)
        {
            // Closing: nothing more runs.
        }
    }

    void Run()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try
            {
                work();
            }
            catch (Exception e) when (!MicErrors.IsFatal(e))
            {
                Debug.WriteLine($"freefall voice: audio work failed: {e}");
            }
        }
    }

    /// <summary>Runs what is queued, then ends the thread (waits up to 5 s).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _queue.CompleteAdding();
        if (!IsCurrent && _thread.Join(TimeSpan.FromSeconds(5)))
        {
            _queue.Dispose();
        }
    }
}
