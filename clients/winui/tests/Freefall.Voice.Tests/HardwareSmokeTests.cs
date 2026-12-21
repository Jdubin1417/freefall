using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Speech.Synthesis;
using Freefall.Voice;

namespace Freefall.Voice.Tests;

/// <summary>Real devices. Explicit: run them on a PC with a microphone and speakers, after a build, with
/// <c>C:\ffart\voice\bin\Freefall.Voice.Tests\debug\Freefall.Voice.Tests.exe -explicit only -trait "Category=Hardware" -showLiveOutput</c>
/// (the test executable under your artifacts path).</summary>
[Trait("Category", "Hardware")]
public sealed class HardwareSmokeTests(ITestOutputHelper output)
{
    [Theory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Default_microphone_delivers_audio(bool echoCancel)
    {
        var cancel = TestContext.Current.CancellationToken;
        var mics = VoiceController.Microphones();
        foreach (var (id, name) in mics)
        {
            output.WriteLine($"microphone: {name} ({id})");
        }
        Assert.NotEmpty(mics);

        using var audio = new AudioThread("Freefall audio smoke");
        WasapiMicrophone? mic = null;
        Exception? error = null;
        var callbacks = 0;
        var chunks = 0;
        var loudest = double.NegativeInfinity;
        var nonZero = false;
        using var opened = new ManualResetEventSlim();
        audio.Post(() =>
        {
            try
            {
                mic = (WasapiMicrophone)new WasapiMicrophoneFactory().Open(null, echoCancel);
                mic.Start(
                    format =>
                    {
                        var mono = new float[format.SampleRate];
                        var pipeline = new CapturePipeline(format, _ => Interlocked.Increment(ref chunks));
                        return data =>
                        {
                            Interlocked.Increment(ref callbacks);
                            pipeline.Push(data);
                            var n = SampleDecoder.ToMono(data, format, mono);
                            var rms = LevelMeter.Rms(mono.AsSpan(0, n));
                            nonZero |= rms > 0;
                            loudest = Math.Max(loudest, 20 * Math.Log10(rms));
                        };
                    },
                    e => error = e);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                error = e;
            }
            opened.Set();
        });
        Assert.True(opened.Wait(TimeSpan.FromSeconds(10), cancel));
        Assert.Null(error);

        await Task.Delay(1_000, cancel);
        var atClose = 0;
        using var closed = new ManualResetEventSlim();
        audio.Post(() =>
        {
            mic!.Dispose();
            atClose = Volatile.Read(ref callbacks);
            closed.Set();
        });
        Assert.True(closed.Wait(TimeSpan.FromSeconds(5), cancel));
        await Task.Delay(200, cancel);

        output.WriteLine($"capture: {mic!.Mode}, {mic.Format}; {callbacks} callbacks, {chunks} chunks of 40 ms, loudest buffer {loudest:0.0} dBFS, any non-zero sample: {nonZero}");
        Assert.Null(error);
        Assert.True(callbacks > 10, $"only {callbacks} callbacks in a second");
        Assert.InRange(chunks, 18, 30);
        Assert.Equal(atClose, Volatile.Read(ref callbacks));
    }

    [Fact(Explicit = true)]
    public async Task Agent_voice_plays_through_the_default_output()
    {
        var cancel = TestContext.Current.CancellationToken;
        using var audio = new AudioThread("Freefall audio smoke");
        using var player = new WasapiVoicePlayer(audio, TimeProvider.System);
        // Half a second of a quiet tone, in two chunks.
        var tone = Signals.Encode(Signals.Sine(12_000, 24_000, 660, 0.05), PcmFormat.Voice);
        player.Enqueue(tone[..12_000]);
        player.Enqueue(tone[12_000..]);
        await Task.Delay(250, cancel);
        output.WriteLine($"playing: {player.Playing}, buffered after 250 ms: {player.Buffered.TotalMilliseconds:0} ms");
        Assert.True(player.Playing);
        Assert.True(player.Buffered < TimeSpan.FromMilliseconds(450));

        await Task.Delay(600, cancel);
        Assert.Equal(TimeSpan.Zero, player.Buffered);
    }

    [Fact(Explicit = true)]
    public void Speech_round_trip_stays_on_this_PC()
    {
        var voices = VoiceController.SystemVoices();
        output.WriteLine($"voices: {string.Join(", ", voices)}");
        Assert.NotEmpty(voices);
        foreach (var r in SpeechRecognitionEngine.InstalledRecognizers())
        {
            output.WriteLine($"recognizer: {r.Name} ({r.Culture.Name})");
        }

        // Speech for the recognizer, synthesized into memory in push to talk's own format.
        byte[] pcm;
        using (var synth = new SpeechSynthesizer())
        using (var stream = new MemoryStream())
        {
            synth.SetOutputToAudioStream(stream, new SpeechAudioFormatInfo(24_000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            synth.Speak("Open the calculator please.");
            synth.SetOutputToNull();
            pcm = stream.ToArray();
        }

        var text = new SapiTranscriber().Transcribe(pcm, "", TestContext.Current.CancellationToken);
        output.WriteLine($"heard: \"{text}\" from {pcm.Length / 48_000.0:0.0} s");
        Assert.Contains("calculator", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Explicit = true)]
    public void Reply_voice_speaks()
    {
        using var speaker = new SapiSpeaker();
        speaker.Speak("Freefall voice check.", null, SpeechRate.ToSapi(0.5));
        Thread.Sleep(2_500);
    }
}
