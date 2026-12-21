using System.Text.Json.Nodes;
using Freefall.Core.Interop;
using Freefall.Core.Session;
using Freefall.Core.Settings;

namespace Freefall.Overlay.Tests;

/// <summary>A native client that records what the app sends and lets a test play the brain and the Rust session.</summary>
sealed class FakeNative : INativeClient
{
    public FakeSession? Session { get; private set; }

    public IReadOnlyList<string> RecipientNames { get; } = ["OpenAI"];

    public PasswordFields Fields { get; set; } = new([], null);

    public string ClientName => "freefall-windows/0.3";

    public IClientSession Open(SessionOptions options, Action<string> onJson, Action<byte[]> onVoice)
    {
        Session = new FakeSession(onJson);
        return Session;
    }

    public BrainPlace PlaceBrain(string url) => new(true, url, null, null);

    public RecipientList Recipients(string sessionCreatedJson, string brainUrl, IReadOnlyDictionary<string, string> baseUrls) =>
        new(RecipientNames, "hosted services: " + string.Join(", ", RecipientNames), null);

    public IReadOnlyList<AppWindowInfo> ListApps() => [];

    public PasswordFields PasswordRects(int x, int y, int waitMs) => Fields;
}

sealed class FakeSession(Action<string> onJson) : IClientSession
{
    readonly object _gate = new();
    readonly List<JsonObject> _sent = [];

    public bool Send(string commandJson)
    {
        lock (_gate)
        {
            _sent.Add(JsonNode.Parse(commandJson)!.AsObject());
        }
        return true;
    }

    public bool SendAudio(ReadOnlySpan<byte> pcm) => true;

    public void Dispose()
    {
    }

    public void Brain(string type, string data = "{}") =>
        onJson($$"""{"type":"{{type}}","id":"e","session":"s_1","ts":0,"data":{{data}}}""");

    public void Note(string json) => onJson(json);

    public List<JsonObject> Commands(string cmd)
    {
        lock (_gate)
        {
            return [.. _sent.Where(s => (string?)s["cmd"] == cmd)];
        }
    }

    public List<JsonObject> Events(string kind)
    {
        lock (_gate)
        {
            return [.. _sent.Where(s => (string?)s["cmd"] == "event" && (string?)s["kind"] == kind)];
        }
    }
}

sealed class FakeBrain : IBrainProvider
{
    public Task<(string Url, string? OwnerToken, IReadOnlyList<string> Notes)> EnsureAsync(AppSettings s, CancellationToken ct) =>
        Task.FromResult<(string, string?, IReadOnlyList<string>)>(("ws://127.0.0.1:8765/v1/session", new string('a', 64), []));

    public void Stop()
    {
    }
}

/// <summary>A temp folder for one test's files.</summary>
sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "freefall-overlay-tests-" + Guid.NewGuid().ToString("N"));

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
