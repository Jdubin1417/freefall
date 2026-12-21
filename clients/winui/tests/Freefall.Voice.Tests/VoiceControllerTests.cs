using NAudio.CoreAudioApi;
using Freefall.Voice;

namespace Freefall.Voice.Tests;

/// <summary>A controller over fakes: inline UI, inline (or queued) audio thread, manual clock.</summary>
sealed class Rig : IDisposable
{
    readonly bool _deferBackground;

    public Rig(IAudioThread? audio = null, bool deferBackground = false)
    {
        _deferBackground = deferBackground;
        Voice = new VoiceController(
            Session,
            Settings.Store,
            work => work(),
            audio ?? new InlineAudioThread(),
            Mics,
            Player,
            Transcriber,
            Speaker,
            Time,
            background: work =>
            {
                if (_deferBackground)
                {
                    Background.Enqueue(work);
                }
                else
                {
                    work();
                }
            });
        Voice.Changed += () => Changes++;
    }

    public FakeSession Session { get; } = new();

    public TempSettings Settings { get; } = new();

    public FakeMicrophoneFactory Mics { get; } = new();

    public FakePlayer Player { get; } = new();

    public FakeTranscriber Transcriber { get; } = new();

    public FakeSpeaker Speaker { get; } = new();

    public ManualTime Time { get; } = new();

    public Queue<Action> Background { get; } = new();

    public VoiceController Voice { get; }

    public int Changes { get; set; }

    public FakeMicrophone Mic => Mics.Last!;

    /// <summary>The session calls other than audio.</summary>
    public IEnumerable<string> Commands => Session.Calls.Where(c => c != "Audio");

    public void Wait(double seconds) => Time.Advance(TimeSpan.FromSeconds(seconds));

    public void Dispose()
    {
        Voice.Dispose();
        Settings.Dispose();
    }
}

public sealed class VoiceControllerTests
{
    // ------------------------------------------------------------ push to talk

    [Fact]
    public void Push_to_talk_sends_begin_audio_then_the_tail_then_end()
    {
        using var rig = new Rig();

        rig.Voice.TalkDown();
        Assert.True(rig.Voice.Listening);
        Assert.Equal([("", false)], rig.Mics.Opens);
        rig.Mic.FeedSine(0.25);
        Assert.All(rig.Session.AudioChunks, c => Assert.Equal(1_920, c.Length));
        rig.Voice.TalkUp();

        var calls = rig.Session.Calls;
        Assert.Equal("BeginTalk", calls[0]);
        Assert.Equal("EndTalk", calls[^1]);
        Assert.All(calls.Skip(1).SkipLast(1), c => Assert.Equal("Audio", c));
        // 0.25 s at 24 kHz: six whole chunks, then the 480-byte tail just before EndTalk.
        Assert.Equal([1_920, 1_920, 1_920, 1_920, 1_920, 1_920, 480], rig.Session.AudioChunks.Select(c => c.Length));
        Assert.True(rig.Mic.Disposed);
        Assert.False(rig.Voice.Listening);
    }

    [Fact]
    public void Key_repeats_and_a_stray_release_do_nothing()
    {
        using var rig = new Rig();

        rig.Voice.TalkUp();
        Assert.Empty(rig.Session.Calls);

        rig.Voice.TalkDown();
        rig.Voice.TalkDown();
        rig.Voice.TalkDown();
        rig.Voice.TalkUp();
        rig.Voice.TalkUp();

        Assert.Equal(["BeginTalk", "EndTalk"], rig.Commands);
        Assert.Single(rig.Mics.Opens);
    }

    [Fact]
    public void Talking_stops_spoken_replies_and_agent_voice()
    {
        using var rig = new Rig();
        rig.Voice.TalkDown();
        Assert.True(rig.Speaker.Cancels >= 1);
        Assert.True(rig.Player.Flushes >= 1);
    }

    [Fact]
    public void A_recording_stops_by_itself_after_two_minutes()
    {
        using var rig = new Rig();
        rig.Voice.TalkDown();
        rig.Mic.FeedSine(0.5);

        rig.Wait(119);
        Assert.DoesNotContain("EndTalk", rig.Commands);
        rig.Wait(1.1);
        Assert.Equal(["BeginTalk", "EndTalk"], rig.Commands);
        Assert.False(rig.Voice.Listening);
        Assert.True(rig.Mic.Disposed);

        rig.Voice.TalkUp();
        Assert.Equal(["BeginTalk", "EndTalk"], rig.Commands);
    }

    [Fact]
    public void Pressing_again_while_the_last_recording_closes_waits_for_its_end()
    {
        var audio = new QueuedAudioThread();
        using var rig = new Rig(audio);
        rig.Voice.TalkDown();
        audio.RunAll();
        rig.Mic.FeedSine(0.1);

        rig.Voice.TalkUp();
        rig.Voice.TalkDown();
        Assert.Equal(["BeginTalk"], rig.Commands);

        audio.RunAll();
        Assert.Equal(["BeginTalk", "EndTalk", "BeginTalk"], rig.Commands);
        Assert.Equal(2, rig.Mics.Opened.Count);
        Assert.True(rig.Voice.Listening);

        rig.Voice.TalkUp();
        audio.RunAll();
        Assert.Equal(["BeginTalk", "EndTalk", "BeginTalk", "EndTalk"], rig.Commands);
    }

    [Fact]
    public void A_tap_while_the_last_recording_closes_is_dropped()
    {
        var audio = new QueuedAudioThread();
        using var rig = new Rig(audio);
        rig.Voice.TalkDown();
        audio.RunAll();

        rig.Voice.TalkUp();
        rig.Voice.TalkDown();
        rig.Voice.TalkUp();
        audio.RunAll();

        Assert.Equal(["BeginTalk", "EndTalk"], rig.Commands);
        Assert.False(rig.Voice.Listening);
    }

    [Fact]
    public void The_chosen_microphone_is_used_from_the_next_recording()
    {
        using var rig = new Rig();
        rig.Voice.TalkDown();
        rig.Settings.Store.Update(s => s.MicDevice = "{0.0.1.00000000}.{usb}");
        rig.Voice.TalkUp();
        rig.Voice.TalkDown();

        Assert.Equal(["", "{0.0.1.00000000}.{usb}"], rig.Mics.Opens.Select(o => o.Device));
    }

    // ------------------------------------------------------------ Live

    [Fact]
    public void Live_streams_while_the_session_says_Live_is_on()
    {
        using var rig = new Rig();

        rig.Voice.ToggleLive();
        Assert.Equal(["StartLive"], rig.Commands);
        Assert.Empty(rig.Mics.Opens);
        Assert.False(rig.Voice.Listening);

        rig.Session.SetLive(true);
        Assert.Equal([("", true)], rig.Mics.Opens);
        Assert.True(rig.Voice.Listening);
        rig.Mic.FeedSine(1.0);
        Assert.Equal(24, rig.Session.AudioChunks.Count);

        // The talk key does nothing while Live has the microphone.
        rig.Voice.TalkDown();
        rig.Voice.TalkUp();

        rig.Session.SetLive(false);
        Assert.True(rig.Mic.Disposed);
        Assert.False(rig.Voice.Listening);
        Assert.Equal(["StartLive"], rig.Commands);
        Assert.Equal(48_000, rig.Session.AudioBytes);
    }

    [Fact]
    public void Toggling_again_stops_Live_and_closes_the_microphone_at_once()
    {
        using var rig = new Rig();
        rig.Voice.ToggleLive();
        rig.Session.SetLive(true);

        rig.Voice.ToggleLive();
        Assert.Equal(["StartLive", "StopLive"], rig.Commands);
        Assert.True(rig.Mic.Disposed);
        Assert.False(rig.Voice.Listening);

        rig.Session.SetLive(false);
        Assert.Single(rig.Mics.Opens);

        rig.Voice.ToggleLive();
        Assert.Equal(["StartLive", "StopLive", "StartLive"], rig.Commands);
    }

    [Fact]
    public void Live_that_comes_on_during_a_recording_opens_after_it()
    {
        using var rig = new Rig();
        rig.Voice.TalkDown();
        rig.Voice.ToggleLive();
        rig.Session.SetLive(true);
        Assert.Single(rig.Mics.Opens);

        rig.Voice.TalkUp();
        Assert.Equal(["BeginTalk", "StartLive", "EndTalk"], rig.Commands);
        Assert.Equal([("", false), ("", true)], rig.Mics.Opens);
        Assert.True(rig.Voice.Listening);
    }

    // ------------------------------------------------------------ on-device fallback

    [Fact]
    public void Fallback_transcribes_the_recording_here_and_submits_it_as_spoken()
    {
        using var rig = new Rig();
        rig.Settings.Store.Update(s => s.SttLanguage = "de-DE");
        rig.Transcriber.Answer = (_, _) => " öffne den Editor ";
        rig.Voice.TalkDown();
        rig.Mic.FeedSine(1.0);
        rig.Voice.TalkUp();

        rig.Session.RaiseFallback();

        var request = Assert.Single(rig.Transcriber.Requests);
        Assert.Equal("de-DE", request.Language);
        Assert.Equal(rig.Session.AudioChunks.SelectMany(c => c).ToArray(), request.Pcm);
        Assert.Equal(48_000, request.Pcm.Length);
        Assert.Equal("Submit:öffne den Editor:True", rig.Session.Calls[^1]);
        Assert.Null(rig.Voice.MicProblem);
    }

    [Fact]
    public void Fallback_that_hears_nothing_says_so()
    {
        using var rig = new Rig();
        rig.Transcriber.Answer = (_, _) => "  ";
        rig.Voice.TalkDown();
        rig.Mic.FeedSine(1.0);
        rig.Voice.TalkUp();

        rig.Session.RaiseFallback();

        Assert.Equal(VoiceText.CouldNotHear, rig.Voice.MicProblem);
        Assert.DoesNotContain(rig.Session.Calls, c => c.StartsWith("Submit", StringComparison.Ordinal));

        rig.Voice.TalkDown();
        Assert.Null(rig.Voice.MicProblem);
    }

    [Fact]
    public void Fallback_without_a_recognizer_says_how_to_install_one()
    {
        using var rig = new Rig();
        rig.Transcriber.Answer = (_, _) => throw new SpeechNotInstalledException();
        rig.Voice.TalkDown();
        rig.Mic.FeedSine(1.0);
        rig.Voice.TalkUp();

        rig.Session.RaiseFallback();

        Assert.Equal(VoiceText.SpeechNotInstalled, rig.Voice.MicProblem);
    }

    [Fact]
    public void A_too_short_recording_is_not_transcribed()
    {
        using var rig = new Rig();
        rig.Voice.TalkDown();
        rig.Mic.FeedSine(0.05);
        rig.Voice.TalkUp();

        rig.Session.RaiseFallback();

        Assert.Empty(rig.Transcriber.Requests);
        Assert.Equal(VoiceText.CouldNotHear, rig.Voice.MicProblem);
    }

    [Fact]
    public void A_late_transcript_for_an_older_recording_is_dropped()
    {
        using var rig = new Rig(deferBackground: true);
        rig.Transcriber.Answer = (_, _) => "old words";
        rig.Voice.TalkDown();
        rig.Mic.FeedSine(1.0);
        rig.Voice.TalkUp();
        rig.Session.RaiseFallback();

        rig.Voice.TalkDown();
        rig.Background.Dequeue()();

        Assert.Single(rig.Transcriber.Requests);
        Assert.DoesNotContain(rig.Session.Calls, c => c.StartsWith("Submit", StringComparison.Ordinal));
    }

    [Fact]
    public void A_fallback_during_a_newer_recording_is_ignored()
    {
        using var rig = new Rig();
        rig.Transcriber.Answer = (_, _) => "words";
        rig.Voice.TalkDown();
        rig.Mic.FeedSine(1.0);
        rig.Voice.TalkUp();
        rig.Voice.TalkDown();
        rig.Mic.FeedSine(0.5);

        rig.Session.RaiseFallback();

        Assert.Empty(rig.Transcriber.Requests);
        Assert.Null(rig.Voice.MicProblem);
    }

    [Fact]
    public void A_tap_too_quick_to_open_the_microphone_still_drops_the_last_recording()
    {
        var audio = new QueuedAudioThread();
        using var rig = new Rig(audio);
        rig.Transcriber.Answer = (_, _) => "old words";
        rig.Voice.TalkDown();
        audio.RunAll();
        rig.Mic.FeedSine(1.0);
        rig.Voice.TalkUp();
        audio.RunAll();

        rig.Voice.TalkDown();
        rig.Voice.TalkUp();
        audio.RunAll();
        Assert.Single(rig.Mics.Opened);

        rig.Session.RaiseFallback();
        Assert.Empty(rig.Transcriber.Requests);
        Assert.Equal(VoiceText.CouldNotHear, rig.Voice.MicProblem);
    }

    // ------------------------------------------------------------ voice out

    [Fact]
    public void Replies_are_spoken_only_when_enabled_and_not_in_Live()
    {
        using var rig = new Rig();
        rig.Session.RaiseSay("not spoken");
        Assert.Empty(rig.Speaker.Spoken);

        rig.Settings.Store.Update(s =>
        {
            s.SpeakReplies = true;
            s.VoiceName = "Microsoft Zira Desktop";
            s.VoiceRate = 1;
        });
        rig.Session.RaiseSay("hello");
        Assert.Equal([("hello", "Microsoft Zira Desktop", 4)], rig.Speaker.Spoken);

        rig.Session.SetLive(true);
        rig.Session.RaiseSay("Live has its own voice");
        Assert.Single(rig.Speaker.Spoken);
    }

    [Fact]
    public void Replies_are_not_spoken_over_a_recording()
    {
        using var rig = new Rig();
        rig.Settings.Store.Update(s => s.SpeakReplies = true);
        rig.Voice.TalkDown();
        rig.Session.RaiseSay("later");
        Assert.Empty(rig.Speaker.Spoken);
    }

    [Fact]
    public void Turning_replies_off_stops_speaking()
    {
        using var rig = new Rig();
        rig.Settings.Store.Update(s => s.SpeakReplies = true);
        var before = rig.Speaker.Cancels;
        rig.Settings.Store.Update(s => s.SpeakReplies = false);
        Assert.Equal(before + 1, rig.Speaker.Cancels);
    }

    [Fact]
    public void The_test_button_speaks_with_the_chosen_voice_and_speed()
    {
        using var rig = new Rig();
        rig.Settings.Store.Update(s =>
        {
            s.VoiceName = "Microsoft David Desktop";
            s.VoiceRate = 0;
        });
        rig.Voice.Speak("Testing");
        Assert.Equal([("Testing", "Microsoft David Desktop", -4)], rig.Speaker.Spoken);
        Assert.Equal(1, rig.Speaker.Cancels);
    }

    [Fact]
    public void Flush_drops_agent_voice_and_stops_speaking()
    {
        using var rig = new Rig();
        rig.Session.RaiseVoice([1, 2, 3, 4]);
        Assert.Single(rig.Player.Enqueued);

        rig.Session.RaiseFlush();
        Assert.Equal(1, rig.Player.Flushes);
        Assert.Equal(1, rig.Speaker.Cancels);
    }

    // ------------------------------------------------------------ problems, level

    [Fact]
    public void Microphone_access_off_is_reported_and_the_recording_still_ends()
    {
        using var rig = new Rig();
        rig.Mics.OpenThrows = new UnauthorizedAccessException();

        rig.Voice.TalkDown();
        Assert.Equal(VoiceText.AccessOff, rig.Voice.MicProblem);
        Assert.False(rig.Voice.Listening);

        rig.Voice.TalkUp();
        Assert.Equal(["BeginTalk", "EndTalk"], rig.Commands);
    }

    [Fact]
    public void No_microphone_is_reported()
    {
        using var rig = new Rig();
        rig.Mics.OpenThrows = new MicrophoneException(VoiceText.NoMicrophone);
        rig.Voice.TalkDown();
        Assert.Equal(VoiceText.NoMicrophone, rig.Voice.MicProblem);
    }

    [Fact]
    public void A_microphone_that_will_not_start_is_released()
    {
        using var rig = new Rig();
        rig.Mics.StartThrows = new CoreAudioException("busy", unchecked((int)0x8889000A));
        rig.Voice.TalkDown();
        Assert.Equal(VoiceText.InUse, rig.Voice.MicProblem);
        Assert.True(rig.Mic.Disposed);
    }

    [Fact]
    public void A_microphone_that_goes_away_is_reported()
    {
        using var rig = new Rig();
        rig.Voice.TalkDown();
        rig.Mic.FeedSine(0.1);

        rig.Mic.Fail(new CoreAudioException("gone", unchecked((int)0x88890004)));

        Assert.Equal(VoiceText.Disconnected, rig.Voice.MicProblem);
        Assert.False(rig.Voice.Listening);
        Assert.True(rig.Mic.Disposed);
        rig.Voice.TalkUp();
        Assert.Equal("EndTalk", rig.Session.Calls[^1]);
    }

    [Fact]
    public void A_stalled_microphone_is_reported_until_audio_resumes()
    {
        using var rig = new Rig();
        rig.Voice.TalkDown();
        rig.Wait(1.0);
        Assert.Null(rig.Voice.MicProblem);

        var changes = rig.Changes;
        rig.Wait(0.6);
        Assert.Equal(VoiceText.NoAudio, rig.Voice.MicProblem);
        Assert.True(rig.Changes > changes);

        rig.Mic.FeedSine(0.02);
        rig.Wait(0.1);
        Assert.Null(rig.Voice.MicProblem);

        rig.Wait(2);
        Assert.Equal(VoiceText.NoAudio, rig.Voice.MicProblem);
        rig.Voice.TalkUp();
        Assert.Null(rig.Voice.MicProblem);
    }

    [Fact]
    public void Level_follows_the_microphone_and_falls_back_to_zero()
    {
        using var rig = new Rig();
        rig.Voice.TalkDown();
        rig.Mic.FeedSine(0.05, amplitude: 0.9);
        rig.Wait(0.07);
        Assert.InRange(rig.Voice.MicLevel, 0.5f, 1f);

        rig.Voice.TalkUp();
        rig.Wait(3);
        Assert.Equal(0f, rig.Voice.MicLevel);
        Assert.Equal(0, rig.Time.ActiveTimers);
    }

    [Fact]
    public void Level_updates_are_throttled()
    {
        using var rig = new Rig();
        rig.Voice.TalkDown();
        var start = rig.Changes;
        var random = new Random(7);
        for (var i = 0; i < 100; i++)
        {
            rig.Mic.FeedSine(0.01, amplitude: random.NextDouble());
            rig.Wait(0.01);
        }
        // One second: at most one change per 66 ms tick.
        Assert.InRange(rig.Changes - start, 1, 16);
    }

    [Fact]
    public void Dispose_closes_everything_without_ending_the_recording()
    {
        var rig = new Rig();
        rig.Voice.TalkDown();
        rig.Mic.FeedSine(0.1);
        var sent = rig.Session.AudioBytes;

        rig.Dispose();

        Assert.True(rig.Mic.Disposed);
        Assert.True(rig.Player.Disposed);
        Assert.True(rig.Speaker.Disposed);
        Assert.Equal(["BeginTalk"], rig.Commands);
        Assert.Equal(sent, rig.Session.AudioBytes);
        Assert.Equal(0, rig.Time.ActiveTimers);

        rig.Voice.TalkDown();
        rig.Session.RaiseVoice([1, 2]);
        Assert.Single(rig.Mics.Opens);
        Assert.Empty(rig.Player.Enqueued);
    }
}
