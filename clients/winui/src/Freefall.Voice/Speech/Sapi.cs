using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Speech.Synthesis;

namespace Freefall.Voice;

/// <summary>
/// Push to talk's last speech path: the Windows (SAPI) recognizer, on this PC
/// only. The recording is read from memory; nothing leaves the computer.
/// </summary>
internal sealed class SapiTranscriber : ITranscriber
{
    public string Transcribe(byte[] pcm, string? language, CancellationToken cancel)
    {
        var info = Recognizer(language);
        using var stream = new MemoryStream(pcm, writable: false);
        using var engine = new SpeechRecognitionEngine(info);
        using var done = new ManualResetEventSlim();
        var parts = new List<string>();
        engine.SpeechRecognized += (_, e) =>
        {
            lock (parts)
            {
                parts.Add(e.Result.Text);
            }
        };
        engine.RecognizeCompleted += (_, _) => done.Set();
        engine.LoadGrammar(new DictationGrammar());
        engine.SetInputToAudioStream(stream, new SpeechAudioFormatInfo(24_000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        engine.RecognizeAsync(RecognizeMode.Multiple);
        // Recognition from memory runs faster than real time; this only bounds a hung engine.
        var limit = TimeSpan.FromSeconds(20 + (pcm.Length / 48_000.0 * 2));
        try
        {
            if (!done.Wait(limit, cancel))
            {
                engine.RecognizeAsyncCancel();
                done.Wait(TimeSpan.FromSeconds(2), CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
            engine.RecognizeAsyncCancel();
            done.Wait(TimeSpan.FromSeconds(2), CancellationToken.None);
            throw;
        }
        lock (parts)
        {
            return string.Join(' ', parts.Select(p => p.Trim()).Where(p => p.Length > 0));
        }
    }

    static RecognizerInfo Recognizer(string? language)
    {
        List<RecognizerInfo> installed;
        try
        {
            installed = [.. SpeechRecognitionEngine.InstalledRecognizers()];
        }
        catch (Exception e) when (e is COMException or PlatformNotSupportedException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new SpeechNotInstalledException(VoiceText.SpeechNotInstalled, e);
        }
        var i = RecognizerChoice.Pick([.. installed.Select(r => r.Culture)], language, CultureInfo.CurrentUICulture);
        return i < 0 ? throw new SpeechNotInstalledException() : installed[i];
    }
}

/// <summary>Spoken replies through a dedicated SAPI synthesizer (created on first use).</summary>
internal sealed class SapiSpeaker : ISpeaker
{
    SpeechSynthesizer? _synth;
    string? _defaultVoice;
    string? _voice;
    bool _broken;
    bool _disposed;

    public void Speak(string text, string? voice, int rate)
    {
        text = text.Trim();
        if (text.Length == 0 || _disposed || Synth() is not { } s)
        {
            return;
        }
        try
        {
            Select(s, voice);
            s.Rate = Math.Clamp(rate, -10, 10);
            s.SpeakAsync(text);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or COMException or PlatformNotSupportedException)
        {
            Debug.WriteLine($"freefall voice: could not speak: {e.Message}");
        }
    }

    public void Cancel()
    {
        try
        {
            _synth?.SpeakAsyncCancelAll();
        }
        catch (Exception e) when (e is InvalidOperationException or COMException or ObjectDisposedException)
        {
            Debug.WriteLine($"freefall voice: could not stop speaking: {e.Message}");
        }
    }

    SpeechSynthesizer? Synth()
    {
        if (_synth is not null || _broken)
        {
            return _synth;
        }
        try
        {
            var s = new SpeechSynthesizer();
            s.SetOutputToDefaultAudioDevice();
            _defaultVoice = s.Voice?.Name;
            _synth = s;
        }
        catch (Exception e) when (e is InvalidOperationException or COMException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            _broken = true;
            Debug.WriteLine($"freefall voice: no speech synthesizer: {e.Message}");
        }
        return _synth;
    }

    void Select(SpeechSynthesizer s, string? voice)
    {
        var wanted = string.IsNullOrWhiteSpace(voice) ? null : voice.Trim();
        if (wanted == _voice)
        {
            return;
        }
        _voice = wanted;
        var name = wanted is null
            ? _defaultVoice
            : AllVoices(s)
                .Where(v => v.Enabled && string.Equals(v.VoiceInfo.Name, wanted, StringComparison.OrdinalIgnoreCase))
                .Select(v => v.VoiceInfo.Name)
                .FirstOrDefault() ?? _defaultVoice;
        if (name is not null && name != s.Voice?.Name)
        {
            s.SelectVoice(name);
        }
    }

    /// <summary>Every installed voice, whatever its language (the culture overload filters by language).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1304", Justification = "All voices are wanted, not those of one culture.")]
    static System.Collections.ObjectModel.ReadOnlyCollection<InstalledVoice> AllVoices(SpeechSynthesizer s) => s.GetInstalledVoices();

    /// <summary>Enabled SAPI voices, by name.</summary>
    public static IReadOnlyList<string> InstalledVoices()
    {
        try
        {
            using var s = new SpeechSynthesizer();
            return [.. AllVoices(s).Where(v => v.Enabled).Select(v => v.VoiceInfo.Name).Distinct().Order(StringComparer.CurrentCultureIgnoreCase)];
        }
        catch (Exception e) when (e is InvalidOperationException or COMException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"freefall voice: no voices: {e.Message}");
            return [];
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Cancel();
        _synth?.Dispose();
        _synth = null;
    }
}
