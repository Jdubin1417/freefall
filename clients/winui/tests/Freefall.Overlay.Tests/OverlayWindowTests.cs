using System.Runtime.ExceptionServices;
using Freefall.Core.Consent;
using Freefall.Core.History;
using Freefall.Core.Memory;
using Freefall.Core.Session;
using Freefall.Core.Settings;
using Freefall.Overlay.Win32;

namespace Freefall.Overlay.Tests;

/// <summary>The real windows on a UI thread with its own message loop, driven by a real
/// SessionController that plays notes from a fake native session.</summary>
public sealed class OverlayWindowTests
{
    static void OnUiThread(Action body)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
#pragma warning disable CA1031 // Rethrown on the test thread.
            catch (Exception e)
#pragma warning restore CA1031
            {
                failure = ExceptionDispatchInfo.Capture(e);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "the UI thread hung");
        failure?.Throw();
    }

    static void Pump(int ms) => MessagePump.Run(TimeSpan.FromMilliseconds(ms));

    static bool PumpUntil(Func<bool> done) => MessagePump.Run(TimeSpan.FromSeconds(5), done);

    static string MarkNote(string cmd, string line) =>
        $$"""{"type":"client.mark","cmd_id":"{{cmd}}","line":"{{line.Replace("\"", "\\\"", StringComparison.Ordinal)}}","verb":"{{line.Split(' ')[0]}}","frame_seq":1,"region":[0,0,800,600],"frame":[800,600],"element":null,"mode":"dry-run"}""";

    [Fact]
    public void Windows_marks_escape_confirm_settings_and_dispose()
    {
        OnUiThread(() =>
        {
            using var dir = new TempDir();
            var native = new FakeNative();
            var settings = new SettingsStore(dir.File("settings.json"));
            var consent = new ConsentStore(dir.File("consent.json"));
            consent.Accept(native.RecipientNames);
            using var session = new SessionController(native, settings, consent, new FakeBrain(),
                new HistoryStore(dir.File("history.json")), new MemoryStore(dir.File("memory.json")), new InlineDispatcher());
            session.ConnectAsync().GetAwaiter().GetResult();
            var s = native.Session!;
            s.Brain("session.created", """{"session":"s_1","brain":"test","provider":"openai:gpt-6-luna"}""");
            s.Note("""{"type":"host.opened","session":"s_1","verified":true,"brain":"ws://127.0.0.1:8765/v1/session","mode":"dry-run"}""");
            Assert.True(session.Ready);

            var overlay = new OverlayController(session, settings, native);
            overlay.Start();
            Pump(250);
            var buddy = Assert.Single(overlay.WindowHandles);
            // Idle: off screen unless the user keeps the companion there.
            Assert.False(Native.IsWindowVisible(buddy));
            settings.Update(x => x.CompanionWhenIdle = true);
            Assert.True(PumpUntil(() => Native.IsWindowVisible(buddy)));
            var ex = (uint)Native.GetWindowLongPtrW(buddy, Native.GWL_EXSTYLE);
            const uint want = Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
            Assert.Equal(want, ex & want);

            // A draw line: acknowledged once, shown on its own layer window.
            s.Note("""{"type":"client.frame","seq":1,"display":1,"region":[0,0,800,600],"frame":[800,600],"private":false}""");
            s.Note(MarkNote("0001", "box 10 10 100 50 \"Save\" @save"));
            Assert.True(PumpUntil(() => s.Commands("mark_done").Count == 1));
            Assert.True((bool)s.Commands("mark_done")[0]["ok"]!);
            Assert.True(PumpUntil(() => overlay.WindowHandles.Count == 2));
            Assert.True(Native.IsWindowVisible(overlay.WindowHandles[1]));

            // A bad one is refused with a reason.
            s.Note(MarkNote("0002", "box 1 2"));
            Assert.True(PumpUntil(() => s.Commands("mark_done").Count == 2));
            Assert.StartsWith("bad_command:", (string?)s.Commands("mark_done")[1]["error"], StringComparison.Ordinal);

            // One Esc clears every drawing, and the brain hears it.
            s.Note("""{"type":"client.escape"}""");
            var cleared = Assert.Single(s.Events("draw.event"));
            Assert.Equal("cleared", (string?)cleared["data"]!["kind"]);
            Assert.Equal("save", (string?)cleared["data"]!["ids"]![0]);
            Assert.True(PumpUntil(() => overlay.WindowHandles.Count == 1));

            // Drawing paused by the user.
            overlay.DrawingPaused = true;
            s.Note(MarkNote("0003", "circle 100 100 20"));
            Assert.True(PumpUntil(() => s.Commands("mark_done").Count == 3));
            Assert.Equal("draw_paused: the user turned drawing off", (string?)s.Commands("mark_done")[2]["error"]);
            overlay.DrawingPaused = false;
            Assert.Equal(["paused", "resumed"], s.Events("draw.event").Skip(1).Select(e => (string?)e["data"]!["kind"]));

            // A confirmation shows its pill and closes when answered.
            s.Brain("confirm.request", """{"confirm_id":"c1","summary":"Press Search","countdown_s":5}""");
            Pump(100);
            Assert.True(Native.IsWindowVisible(buddy));
            s.Note("""{"type":"client.confirm","confirm_id":"c1","approved":false,"by":"user"}""");
            Assert.Empty(s.Commands("confirm"));

            // Settings: the companion hidden, the drawing layer still answers.
            settings.Update(x => x.ShowBuddy = false);
            Assert.True(PumpUntil(() => !Native.IsWindowVisible(buddy)));

            overlay.Dispose();
            Assert.False(Native.IsWindow(buddy));
            Assert.Empty(overlay.WindowHandles);
        });
    }
}
