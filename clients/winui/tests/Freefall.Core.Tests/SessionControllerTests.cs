using Freefall.Core.Consent;
using Freefall.Core.History;
using Freefall.Core.Memory;
using Freefall.Core.Overlay;
using Freefall.Core.Protocol;
using Freefall.Core.Session;
using Freefall.Core.Settings;

namespace Freefall.Core.Tests;

public sealed class SessionControllerTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly FakeNative _native = new();
    readonly FakeBrain _brain = new();
    readonly SettingsStore _settings;
    readonly ConsentStore _consent;
    readonly HistoryStore _history;
    readonly MemoryStore _memory;
    DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    readonly SessionController _c;

    public SessionControllerTests()
    {
        _settings = new SettingsStore(_dir.File("settings.json"));
        _consent = new ConsentStore(_dir.File("consent.json"));
        _history = new HistoryStore(_dir.File("history.json"));
        _memory = new MemoryStore(_dir.File("memory.json"));
        _c = new SessionController(_native, _settings, _consent, _brain, _history, _memory, new InlineDispatcher(),
            new ReconnectPolicy([0, 0]), () => _now);
    }

    public void Dispose()
    {
        _c.Dispose();
        _dir.Dispose();
    }

    FakeSession S => _native.Session!;

    async Task Connected(bool consented = true)
    {
        if (consented)
        {
            _consent.Accept(_native.RecipientNames);
        }
        await _c.ConnectAsync();
        S.Brain("session.created", """{"session":"s_1","brain":"test","provider":"openai:gpt-6-luna"}""");
        S.Note("""{"type":"host.opened","session":"s_1","verified":true,"brain":"ws://127.0.0.1:8765/v1/session","mode":"dry-run"}""");
    }

    [Fact]
    public async Task Nothing_is_sent_before_the_user_accepts_the_recipients()
    {
        ConsentRequest? asked = null;
        _c.ConsentNeeded += r => asked = r;
        await _c.ConnectAsync();
        _c.Submit("open notepad");
        S.Brain("session.created", """{"session":"s_1","brain":"test","provider":"openai:gpt-6-luna"}""");
        S.Note("""{"type":"host.opened","session":"s_1","verified":true,"brain":"b","mode":"dry-run"}""");
        Assert.NotNull(asked);
        Assert.True(asked.FirstTime);
        Assert.Equal(["OpenAI"], asked.Recipients);
        Assert.Empty(S.Commands("text"));
        Assert.False(_c.Ready);
        Assert.NotEqual(Connection.Connected, _c.Connection);

        _c.AcceptConsent(asked);
        Assert.True(_c.Ready);
        Assert.Equal(Connection.Connected, _c.Connection);
        Assert.Equal("open notepad", (string?)S.Commands("text").Single()["text"]);
        Assert.False(_consent.NeedsYes(["OpenAI"]));
    }

    [Fact]
    public async Task A_new_recipient_asks_again_and_a_no_closes_the_session()
    {
        _consent.Accept(["OpenAI"]);
        _native.RecipientNames = ["OpenAI", "Google"];
        ConsentRequest? asked = null;
        _c.ConsentNeeded += r => asked = r;
        await _c.ConnectAsync();
        S.Brain("session.created", """{"session":"s_1","brain":"test"}""");
        Assert.NotNull(asked);
        Assert.False(asked.FirstTime);
        Assert.Equal(["Google"], asked.NewOnes);
        _c.Submit("hello");
        _c.DeclineConsent(asked);
        Assert.True(S.Disposed);
        Assert.Empty(S.Commands("text"));
        Assert.Equal(Connection.Off, _c.Connection);
        Assert.Equal("Not sending anything.", _c.ConnectionDetail);
    }

    [Fact]
    public async Task Requests_made_while_connecting_go_out_once_the_session_is_ready()
    {
        await Connected();
        Assert.True(_c.Ready);
        _c.Submit("  find the report  ", spoken: true);
        var text = S.Commands("text").Single();
        Assert.Equal("find the report", (string?)text["text"]);
        Assert.True((bool?)text["spoken"]);
        Assert.Equal("find the report", _c.CurrentTask!.Title);
        Assert.Equal("starting", _c.CurrentTask.State);
    }

    [Fact]
    public async Task A_confirmation_takes_no_yes_in_its_first_half_second_and_a_no_any_time()
    {
        await Connected();
        PendingConfirm? asked = null;
        _c.ConfirmRequested += p => asked = p;
        S.Brain("confirm.request", """{"confirm_id":"k1","summary":"Send the mail","countdown_s":30}""");
        Assert.NotNull(asked);
        Assert.Equal(3, asked.Seconds); // the shorter of the brain's 30 s and Settings' 3 s
        Assert.False(_c.Approve("k1"));
        Assert.Empty(S.Commands("confirm"));
        _now += TimeSpan.FromMilliseconds(600);
        Assert.False(_c.Approve("other"));
        Assert.True(_c.Approve("k1"));
        Assert.True((bool?)S.Commands("confirm").Single()["approved"]);
        S.Note("""{"type":"client.confirm","confirm_id":"k1","approved":true,"by":"the user"}""");
        Assert.Null(_c.Confirm);

        S.Brain("confirm.request", """{"confirm_id":"k2","summary":"Delete it","countdown_s":5}""");
        _c.Deny("k2");
        Assert.False((bool?)S.Commands("confirm").Last()["approved"]);
    }

    [Fact]
    public async Task A_mark_with_no_overlay_is_acknowledged_and_one_with_an_overlay_waits_for_it()
    {
        await Connected();
        S.Note("""{"type":"client.mark","cmd_id":"c1","line":"box 1 2 3 4","verb":"box","frame_seq":1,"region":[0,0,100,100],"frame":[50,50],"element":null,"mode":"dry-run"}""");
        Assert.True((bool?)S.Commands("mark_done").Single()["ok"]);

        MarkRequest? shown = null;
        _c.MarkRequested += m => shown = m;
        S.Note("""{"type":"client.mark","cmd_id":"c2","line":"arrow 1 2 3 4","verb":"arrow","frame_seq":1,"region":[10,20,100,100],"frame":[50,50],"element":{"n":3,"role":"button","x":1,"y":2,"w":3,"h":4},"mode":"guide"}""");
        Assert.NotNull(shown);
        Assert.Equal(new FrameMapping(10, 20, 100, 100, 50, 50), shown.Mapping);
        Assert.Equal(3, shown.Element!.N);
        Assert.Single(S.Commands("mark_done"));
        _c.MarkDone("c2", false, "draw_paused: the user turned drawing off");
        var done = S.Commands("mark_done").Last();
        Assert.False((bool?)done["ok"]);
        Assert.Equal("draw_paused: the user turned drawing off", (string?)done["error"]);
    }

    [Fact]
    public async Task A_finished_task_goes_to_history_with_its_steps_and_into_memory_when_on()
    {
        _settings.Update(s => s.MemoryOn = true);
        await Connected();
        _c.Submit("Remember that I use Edge");
        S.Brain("task.updated", """{"task_id":7,"state":"active","title":"Use Edge","origin":"user"}""");
        S.Brain("computer.commands", """{"frame_seq":1,"cmds":[{"cmd_id":"c1","line":"click 10 20"},{"cmd_id":"c2","line":"type \"x\""}]}""");
        S.Note("""{"type":"client.acting","cmd_id":"c1","line":"click 10 20","point":[15.5,25.5]}""");
        Assert.Equal("running", _c.CurrentTask!.Steps[0].Status);
        S.Note("""{"type":"client.executed","cmd_id":"c1","line":"click 10 20","ok":true,"error":null,"observed":{"via":"dry-run"}}""");
        S.Note("""{"type":"client.executed","cmd_id":"c2","line":"type \"x\"","ok":false,"error":"stale_target","observed":null}""");
        S.Brain("clock.report", """{"cmd_id":"c1","obs":0.1,"inf":0.5}""");
        S.Brain("say", """{"text":"Done: Edge is set."}""");
        S.Brain("task.updated", """{"task_id":7,"state":"done","title":"Use Edge"}""");

        var entry = Assert.Single(_history.Entries);
        Assert.Equal("done", entry.State);
        Assert.Equal("7", entry.TaskId);
        Assert.Equal(2, entry.Steps.Count);
        Assert.True(entry.Steps[0].Ok);
        Assert.Equal("dry-run", entry.Steps[0].Via);
        Assert.Equal("stale_target", entry.Steps[1].Error);
        Assert.Equal(0.5, entry.Steps[0].Timings[2]);
        Assert.Equal("Done: Edge is set.", entry.Answer);
        Assert.Equal("Remember that I use Edge", _memory.Current.Tasks.Single().Text);
        Assert.Equal("I use Edge", _memory.Current.Preferences.Single().Text);
        Assert.False(_c.CurrentTask.Running);
        Assert.Same(_c.CurrentTask, _c.Recent[0]);
    }

    [Fact]
    public async Task A_replay_is_never_recorded()
    {
        await Connected();
        _c.Submit("again", replay: true);
        Assert.True((bool?)S.Commands("text").Single()["replay"]);
        S.Brain("task.updated", """{"task_id":1,"state":"active","title":"again"}""");
        S.Brain("task.updated", """{"task_id":1,"state":"done","title":"again"}""");
        Assert.Empty(_history.Entries);
    }

    [Fact]
    public async Task Stop_stops_everything_and_the_next_request_gets_a_new_session()
    {
        await Connected();
        _c.Submit("do it");
        S.Brain("task.updated", """{"task_id":1,"state":"active","title":"do it"}""");
        Notice? notice = null;
        _c.NoticeRaised += n => notice = n;
        _c.Stop();
        Assert.Single(S.Commands("stop"));
        var first = S;
        first.Note("""{"type":"client.nack","scope":"escape","cmd_ids":["c1"],"released":[]}""");
        first.Note("""{"type":"host.ended","exit":"stopped"}""");
        Assert.True(first.Disposed);
        Assert.Equal("stopped", _history.Entries.Single().State);
        Assert.Equal(Notice.StoppedByUser, notice);
        // The new session opens asynchronously (as after a lost connection).
        for (var i = 0; i < 50 && _native.Opened.Count < 2; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.Equal(2, _native.Opened.Count);
        Assert.NotSame(first, S);
    }

    [Fact]
    public async Task A_lost_connection_is_retried_then_given_up_with_a_notice()
    {
        await Connected();
        var notices = new List<Notice>();
        _c.NoticeRaised += notices.Add;
        S.Note("""{"type":"host.ended","exit":"error","error":"brain closed the session"}""");
        Assert.StartsWith("Lost the brain", notices.Last().Short, StringComparison.Ordinal);
        for (var i = 0; i < 50 && _native.Opened.Count < 2; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.Equal(2, _native.Opened.Count);
    }

    [Fact]
    public void Session_options_follow_the_settings()
    {
        _settings.Update(s =>
        {
            s.Mode = "background";
            s.DrawingOn = true;
            s.DrawingsVisible = true;
            s.Countdown = 99;
        });
        var full = _c.OptionsFor(_settings.Current, "ws://127.0.0.1:1/v1/session", "t");
        Assert.Equal("dry-run", full.Mode); // background needs a Private app on Windows
        Assert.Null(full.Private);
        Assert.Equal(["live", "voice.out", "draw", "draw.visible"], full.Capabilities);
        Assert.Equal(10, full.ConfirmWaitSeconds);

        _settings.Update(s =>
        {
            s.CaptureMode = "app";
            s.PrivateApp = "notepad";
        });
        var app = _c.OptionsFor(_settings.Current, "ws://127.0.0.1:1/v1/session", "t");
        Assert.Equal("background", app.Mode);
        Assert.Equal("notepad", app.Private);
        Assert.DoesNotContain("draw.visible", app.Capabilities); // Private frames never show drawings

        _settings.Update(s => s.Mode = "drive");
        Assert.Equal("dry-run", _c.OptionsFor(_settings.Current, "u", null).Mode);
        _settings.Update(s => s.DriveConsent = true);
        var drive = _c.OptionsFor(_settings.Current, "u", null);
        Assert.Equal("drive", drive.Mode);
        Assert.True(drive.DriveConsent);
    }

    [Fact]
    public async Task Live_is_refused_when_voice_stays_local_and_asks_consent_for_its_company()
    {
        _settings.Update(s => s.VoiceLocal = true);
        await Connected();
        Notice? notice = null;
        _c.NoticeRaised += n => notice = n;
        _c.StartLive();
        Assert.Equal(Notice.LiveRefusedLocal, notice);
        Assert.Empty(S.Events("live.start"));

        _settings.Update(s => s.VoiceLocal = false);
        ConsentRequest? asked = null;
        _c.ConsentNeeded += r => asked = r;
        _c.StartLive();
        Assert.NotNull(asked);
        Assert.True(asked.ForLive);
        Assert.Contains("Google", asked.Recipients);
        _c.AcceptConsent(asked);
        var start = S.Events("live.start").Single();
        Assert.Equal("gemini-live:gemini-live-1", (string?)start["data"]!["provider"]);
        S.Brain("live.state", """{"on":true,"provider":"gemini-live"}""");
        Assert.True(_c.LiveOn);
    }

    [Fact]
    public async Task Push_to_talk_audio_waits_for_the_session_then_ends_with_audio_end()
    {
        _consent.Accept(_native.RecipientNames);
        _c.BeginTalk();
        _c.Audio(new byte[] { 1, 0, 2, 0 });
        _c.EndTalk(); // released before the session was ready
        for (var i = 0; i < 50 && _native.Session is null; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Empty(S.Audio);
        Assert.Empty(S.Events("input.audio.end"));
        S.Brain("session.created", """{"session":"s_1","brain":"t"}""");
        S.Note("""{"type":"host.opened","session":"s_1","verified":false,"brain":"b","mode":"dry-run"}""");
        Assert.Single(S.Audio);
        Assert.Equal(["audio", "event:input.audio.end"], S.Order);
        _c.BeginTalk();
        _c.Audio(new byte[] { 3, 0 });
        Assert.Equal(2, S.Audio.Count);
        _c.EndTalk();
        Assert.Equal(2, S.Events("input.audio.end").Count());
    }

    [Fact]
    public async Task A_speech_fallback_error_goes_to_on_device_speech_not_to_the_problem_card()
    {
        await Connected();
        BrainError? fallback = null;
        _c.SpeechFallback += e => fallback = e;
        S.Brain("error", """{"code":"audio","message":"could not transcribe","speech_fallback":true}""");
        Assert.NotNull(fallback);
        Assert.Null(_c.Problem);
        S.Brain("error", """{"code":"missing_key","message":"No key for OpenAI. See Settings."}""");
        Assert.Equal("No key for OpenAI. See Settings.", _c.Problem!.Short);
    }

    [Fact]
    public async Task Memory_goes_with_a_new_session_when_on()
    {
        _settings.Update(s => s.MemoryOn = true);
        _memory.Record("I prefer dark mode");
        await Connected();
        var set = S.Events("memory.set").Single();
        Assert.Contains("Stated preferences: I prefer dark mode", (string?)set["data"]!["text"], StringComparison.Ordinal);
    }
}
