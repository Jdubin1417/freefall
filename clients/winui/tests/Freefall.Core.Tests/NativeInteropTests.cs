using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Freefall.Core.Interop;

namespace Freefall.Core.Tests;

/// <summary>
/// The real freefall_windows_ffi.dll from C#, with fake backends (nothing on
/// this PC is captured or touched): a loopback WebSocket plays the brain.
/// Skipped when the DLL has not been built (scripts\build-native.ps1).
/// </summary>
public sealed class NativeInteropTests
{
    static bool HaveDll => File.Exists(Path.Combine(AppContext.BaseDirectory, "freefall_windows_ffi.dll"));

    /// <summary>A one-connection WebSocket server: the HTTP upgrade by hand, then .NET's WebSocket.</summary>
    sealed class FakeBrain : IAsyncDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        TcpClient? _client;
        WebSocket? _ws;

        public FakeBrain() => _listener.Start();

        public string Url => $"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1/session";

        public async Task AcceptAsync(CancellationToken ct)
        {
            _client = await _listener.AcceptTcpClientAsync(ct);
            var stream = _client.GetStream();
            var request = new StringBuilder();
            var buf = new byte[1];
            while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(buf, ct) == 0)
                {
                    throw new IOException("closed during the handshake");
                }
                request.Append((char)buf[0]);
            }
            var key = request.ToString().Split("\r\n")
                .First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                .Split(':', 2)[1].Trim();
            // RFC 6455 fixes SHA-1 for the handshake; it protects nothing here.
#pragma warning disable CA5350
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
#pragma warning restore CA5350
            var reply = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), ct);
            _ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
        }

        /// <summary>The next text event of <paramref name="type"/> (skipping others and media).</summary>
        public async Task<JsonObject> HearAsync(string type, CancellationToken ct)
        {
            var buf = new byte[1 << 20];
            while (true)
            {
                var total = 0;
                ValueWebSocketReceiveResult r;
                do
                {
                    r = await _ws!.ReceiveAsync(buf.AsMemory(total), ct);
                    total += r.Count;
                }
                while (!r.EndOfMessage);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    throw new IOException("closed before " + type);
                }
                if (r.MessageType == WebSocketMessageType.Text)
                {
                    var o = JsonNode.Parse(Encoding.UTF8.GetString(buf, 0, total))!.AsObject();
                    if ((string?)o["type"] == type)
                    {
                        return o["data"]!.AsObject();
                    }
                }
            }
        }

        public Task SayAsync(string type, string data, CancellationToken ct) =>
            _ws!.SendAsync(
                Encoding.UTF8.GetBytes($$"""{"type":"{{type}}","id":"e","session":"s_1","ts":0,"data":{{data}}}"""),
                WebSocketMessageType.Text, true, ct);

        public async ValueTask DisposeAsync()
        {
            _ws?.Dispose();
            _client?.Dispose();
            _listener.Stop();
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_session_runs_through_the_real_native_client()
    {
        Assert.SkipUnless(HaveDll, "freefall_windows_ffi.dll is not built (clients\\winui\\scripts\\build-native.ps1)");
        var ct = TestContext.Current.CancellationToken;
        var native = new NativeClient();
        Assert.StartsWith("freefall-windows/", native.ClientName, StringComparison.Ordinal);

        await using var brain = new FakeBrain();
        var events = new BlockingCollection<JsonObject>();
        var voice = new BlockingCollection<byte[]>();
        var accept = brain.AcceptAsync(ct);
        using var session = native.Open(
            new SessionOptions { Brain = brain.Url, Fake = true, Capabilities = ["draw"], ConfirmWaitSeconds = 5 },
            json => events.Add(JsonNode.Parse(json)!.AsObject()),
            voice.Add);
        await accept;

        JsonObject Heard(string type)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (true)
            {
                var e = events.Take(timeout.Token);
                if ((string?)e["type"] == type)
                {
                    return e;
                }
            }
        }

        var create = await brain.HearAsync("session.create", ct);
        Assert.Equal("windows", (string?)create["platform"]);
        Assert.Equal("screen", (string?)create["capture"]);
        await brain.SayAsync("session.created", """{"session":"s_1","brain":"fake-brain"}""", ct);
        Assert.Equal("s_1", (string?)Heard("session.created")["data"]!["session"]);
        Assert.False((bool?)Heard("host.opened")["verified"]);

        Assert.True(session.Send(SessionCommands.Text("show me")));
        var meta = await brain.HearAsync("media.frame.meta", ct);
        Assert.Equal("show me", (string?)(await brain.HearAsync("input.text.append", ct))["text"]);
        Assert.Equal((int)meta["seq"]!, (int)Heard("client.frame")["seq"]!);

        await brain.SayAsync("confirm.request", """{"confirm_id":"k1","summary":"send it","countdown_s":5}""", ct);
        Heard("confirm.request");
        Assert.True(session.Send(SessionCommands.Confirm("k1", true)));
        Assert.True((bool?)(await brain.HearAsync("confirm.reply", ct))["approved"]);

        await brain.SayAsync("computer.commands", $$"""{"frame_seq":{{meta["seq"]}},"cmds":[{"cmd_id":"c1","line":"circle 10 10 5"}]}""", ct);
        var mark = Heard("client.mark");
        Assert.Equal("circle", (string?)mark["verb"]);
        Assert.True(session.Send(SessionCommands.MarkDone("c1", true)));
        var results = await brain.HearAsync("computer.command.results", ct);
        Assert.Equal("overlay", (string?)results["results"]![0]!["observed"]!["via"]);

        Assert.True(session.SendAudio(new byte[] { 1, 0, 2, 0 }));
        Assert.False(session.Send("""{"cmd":"teleport"}"""));

        Assert.True(session.Send(SessionCommands.Stop()));
        Assert.Equal("escape", (string?)(await brain.HearAsync("computer.input.nack", ct))["scope"]);
        Assert.Equal("stopped", (string?)Heard("host.ended")["exit"]);
        Assert.False(session.Send(SessionCommands.Text("after the stop")));
    }

    [Fact]
    public void A_refused_configuration_throws_with_the_reason()
    {
        Assert.SkipUnless(HaveDll, "freefall_windows_ffi.dll is not built");
        var native = new NativeClient();
        var e = Assert.Throws<SessionRefusedException>(() =>
            native.Open(new SessionOptions { Mode = "drive" }, _ => { }, _ => { }));
        Assert.Contains("Allow Drive mode", e.Message, StringComparison.Ordinal);
        Assert.Throws<SessionRefusedException>(() =>
            native.Open(new SessionOptions { Brain = "ws://10.0.0.9:8765/v1/session" }, _ => { }, _ => { }));
    }

    [Fact]
    public void Helpers_answer_through_the_native_client()
    {
        Assert.SkipUnless(HaveDll, "freefall_windows_ffi.dll is not built");
        var native = new NativeClient();
        var r = native.Recipients(
            """{"session":"s","brain":"b","provider":"anthropic:claude","decider":"local","stt":"off"}""",
            "ws://127.0.0.1:8765/v1/session",
            new Dictionary<string, string>());
        Assert.Equal(["Anthropic"], r.Names);
        Assert.Contains("Anthropic (planner)", r.Line, StringComparison.Ordinal);
        using var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        var place = native.PlaceBrain($"ws://127.0.0.1:{port}/v1/session");
        Assert.True(place.Start);
        Assert.Null(place.Error);
        Assert.NotNull(native.ListApps());
        var pw = native.PasswordRects(10, 10, 2000);
        Assert.True(pw.Error is null || pw.Error.Length > 0);
    }
}
