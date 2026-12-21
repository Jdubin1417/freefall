using System.Text.Json.Nodes;
using Freefall.Core.Interop;
using Freefall.Core.Session;
using Freefall.Core.Settings;

namespace Freefall.Core.Tests;

/// <summary>A native client that records what the app sends and lets a test play the brain.</summary>
sealed class FakeNative : INativeClient
{
    public List<SessionOptions> Opened { get; } = [];
    public FakeSession? Session { get; private set; }
    public IReadOnlyList<string> RecipientNames { get; set; } = ["OpenAI"];

    public string ClientName => "freefall-windows/0.3";

    public IClientSession Open(SessionOptions options, Action<string> onJson, Action<byte[]> onVoice)
    {
        Opened.Add(options);
        Session = new FakeSession(onJson, onVoice);
        return Session;
    }

    public BrainPlace PlaceBrain(string url) => new(true, url, null, null);

    public RecipientList Recipients(string sessionCreatedJson, string brainUrl, IReadOnlyDictionary<string, string> baseUrls) =>
        new(RecipientNames, "hosted services: " + string.Join(", ", RecipientNames), null);

    public IReadOnlyList<AppWindowInfo> ListApps() => [];

    public PasswordFields PasswordRects(int x, int y, int waitMs) => new([], null);
}

sealed class FakeSession(Action<string> onJson, Action<byte[]> onVoice) : IClientSession
{
    public List<JsonObject> Sent { get; } = [];
    public List<byte[]> Audio { get; } = [];
    /// <summary>Everything sent, in order: "audio" or the command (with the event kind).</summary>
    public List<string> Order { get; } = [];
    public bool Disposed { get; private set; }

    public bool Send(string commandJson)
    {
        if (Disposed)
        {
            return false;
        }
        var o = JsonNode.Parse(commandJson)!.AsObject();
        Sent.Add(o);
        Order.Add((string?)o["cmd"] == "event" ? "event:" + (string?)o["kind"] : (string)o["cmd"]!);
        return true;
    }

    public bool SendAudio(ReadOnlySpan<byte> pcm)
    {
        Audio.Add(pcm.ToArray());
        Order.Add("audio");
        return !Disposed;
    }

    public void Dispose() => Disposed = true;

    /// <summary>The brain (or the Rust session) says something.</summary>
    public void Brain(string type, string data = "{}") =>
        onJson($$"""{"type":"{{type}}","id":"e","session":"s_1","ts":0,"data":{{data}}}""");

    public void Note(string json) => onJson(json);

    public void Voice(byte[] pcm) => onVoice(pcm);

    public IEnumerable<JsonObject> Commands(string cmd) => Sent.Where(s => (string?)s["cmd"] == cmd);

    public IEnumerable<JsonObject> Events(string kind) => Sent.Where(s => (string?)s["cmd"] == "event" && (string?)s["kind"] == kind);
}

sealed class FakeBrain : IBrainProvider
{
    public int Stops { get; private set; }
    public int Starts { get; private set; }

    public Task<(string Url, string? OwnerToken, IReadOnlyList<string> Notes)> EnsureAsync(AppSettings s, CancellationToken ct)
    {
        Starts++;
        return Task.FromResult<(string, string?, IReadOnlyList<string>)>(("ws://127.0.0.1:8765/v1/session", new string('a', 64), []));
    }

    public void Stop() => Stops++;
}

/// <summary>A temp folder for one test's files.</summary>
sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "freefall-tests-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
