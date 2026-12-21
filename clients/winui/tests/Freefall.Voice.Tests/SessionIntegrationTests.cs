using System.Text.Json.Nodes;
using Freefall.Core.Consent;
using Freefall.Core.History;
using Freefall.Core.Interop;
using Freefall.Core.Memory;
using Freefall.Core.Session;
using Freefall.Core.Settings;
using Freefall.Voice;

namespace Freefall.Voice.Tests;

/// <summary>The real <see cref="SessionController"/> behind the voice controller, over a fake native session.</summary>
public sealed class SessionIntegrationTests
{
    sealed class FakeNative : INativeClient
    {
        public FakeClientSession? Session { get; private set; }

        public Action<string>? OnJson { get; private set; }

        public Action<byte[]>? OnVoice { get; private set; }

        public string ClientName => "test";

        public IClientSession Open(SessionOptions options, Action<string> onJson, Action<byte[]> onVoice)
        {
            OnJson = onJson;
            OnVoice = onVoice;
            Session = new FakeClientSession();
            return Session;
        }

        public BrainPlace PlaceBrain(string url) => new(false, url, null, null);

        public RecipientList Recipients(string sessionCreatedJson, string brainUrl, IReadOnlyDictionary<string, string> baseUrls) =>
            new(["This PC"], "Everything stays on this PC.", null);

        public IReadOnlyList<AppWindowInfo> ListApps() => [];

        public PasswordFields PasswordRects(int x, int y, int waitMs) => new([], null);
    }

    /// <summary>Everything sent, in order: commands as their JSON, audio as "audio:bytes".</summary>
    sealed class FakeClientSession : IClientSession
    {
        readonly List<string> _sent = [];

        public IReadOnlyList<string> Sent
        {
            get
            {
                lock (_sent)
                {
                    return [.. _sent];
                }
            }
        }

        public bool Send(string commandJson)
        {
            lock (_sent)
            {
                _sent.Add(commandJson);
            }
            return true;
        }

        public bool SendAudio(ReadOnlySpan<byte> pcm)
        {
            lock (_sent)
            {
                _sent.Add($"audio:{pcm.Length}");
            }
            return true;
        }

        public void Dispose()
        {
        }
    }

    sealed class FakeBrain : IBrainProvider
    {
        public Task<(string Url, string? OwnerToken, IReadOnlyList<string> Notes)> EnsureAsync(AppSettings s, CancellationToken ct) =>
            Task.FromResult<(string, string?, IReadOnlyList<string>)>(("ws://127.0.0.1:8765/v1/session", null, []));

        public void Stop()
        {
        }
    }

    static string Kind(string command)
    {
        var o = JsonNode.Parse(command)!.AsObject();
        return o["cmd"]!.GetValue<string>() == "event" ? o["kind"]!.GetValue<string>() : o["cmd"]!.GetValue<string>();
    }

    [Fact]
    public async Task Voice_drives_a_real_session()
    {
        using var temp = new TempSettings();
        temp.Store.Update(s => s.SpeakReplies = true);
        var consent = new ConsentStore(temp.File("consent.json"));
        consent.Accept(["This PC", "Google"]);
        var native = new FakeNative();
        using var session = new SessionController(
            native,
            temp.Store,
            consent,
            new FakeBrain(),
            new HistoryStore(temp.File("history.json")),
            new MemoryStore(temp.File("memory.json")),
            new InlineDispatcher());
        await session.ConnectAsync();
        native.OnJson!("""{"type":"session.created","data":{"session":"s1","brain":"b"}}""");
        native.OnJson!("""{"type":"host.opened","session":"s1","verified":true,"brain":"b","mode":"dry-run"}""");
        Assert.True(session.Ready);

        var mics = new FakeMicrophoneFactory();
        var player = new FakePlayer();
        var speaker = new FakeSpeaker();
        var transcriber = new FakeTranscriber { Answer = (_, _) => "open the calculator" };
        using var voice = new VoiceController(
            new SessionVoiceAdapter(session),
            temp.Store,
            work => work(),
            new InlineAudioThread(),
            mics,
            player,
            transcriber,
            speaker,
            new ManualTime(),
            background: work => work());

        // Push to talk: audio, then its end.
        voice.TalkDown();
        Assert.True(session.Talking);
        mics.Last!.FeedSine(0.5);
        voice.TalkUp();
        Assert.False(session.Talking);
        var sent = native.Session!.Sent;
        var end = sent.ToList().FindIndex(c => c.StartsWith('{') && Kind(c) == "input.audio.end");
        Assert.Equal(sent.Count - 1, end);
        Assert.Equal(24_000, sent.Where(c => c.StartsWith("audio:", StringComparison.Ordinal)).Sum(c => int.Parse(c[6..], System.Globalization.CultureInfo.InvariantCulture)));

        // The brain could not transcribe it: this PC does, and the text goes back as spoken.
        native.OnJson!("""{"type":"error","data":{"code":"audio","message":"no speech model","speech_fallback":true}}""");
        var text = JsonNode.Parse(native.Session.Sent[^1])!.AsObject();
        Assert.Equal("text", text["cmd"]!.GetValue<string>());
        Assert.Equal("open the calculator", text["text"]!.GetValue<string>());
        Assert.True(text["spoken"]!.GetValue<bool>());

        // A spoken reply, and the agent's voice.
        native.OnJson!("""{"type":"say","data":{"text":"Opening it now."}}""");
        Assert.Equal("Opening it now.", Assert.Single(speaker.Spoken).Text);
        native.OnVoice!([1, 0, 2, 0]);
        Assert.Single(player.Enqueued);

        // Live: the microphone follows live.state, and Live audio never ends with input.audio.end.
        voice.ToggleLive();
        Assert.Equal("live.start", Kind(native.Session.Sent[^1]));
        native.OnJson!("""{"type":"live.state","data":{"on":true,"provider":"gemini-live"}}""");
        Assert.True(voice.Listening);
        Assert.True(mics.Last!.Started);
        mics.Last.FeedSine(0.2);
        native.OnJson!("""{"type":"live.state","data":{"on":false}}""");
        Assert.False(voice.Listening);
        Assert.True(mics.Opens[^1].EchoCancel);
        var afterLive = native.Session.Sent.SkipWhile(c => !(c.StartsWith('{') && Kind(c) == "live.start")).ToList();
        Assert.DoesNotContain(afterLive, c => c.StartsWith('{') && Kind(c) == "input.audio.end");
        Assert.Equal(9_600, afterLive.Where(c => c.StartsWith("audio:", StringComparison.Ordinal)).Sum(c => int.Parse(c[6..], System.Globalization.CultureInfo.InvariantCulture)));
    }
}
