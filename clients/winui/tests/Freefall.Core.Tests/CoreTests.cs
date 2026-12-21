using Freefall.Core.Brain;
using Freefall.Core.Consent;
using Freefall.Core.Diagnostics;
using Freefall.Core.Interop;
using Freefall.Core.Overlay;
using Freefall.Core.Protocol;
using Freefall.Core.Providers;
using Freefall.Core.Secrets;
using Freefall.Core.Settings;
using Freefall.Core.Shortcuts;

namespace Freefall.Core.Tests;

public sealed class StepWordsTests
{
    [Theory]
    [InlineData("click 712 116", "Clicked")]
    [InlineData("click #4", "Pressed")]
    [InlineData("type \"hello \\\"you\\\"\"", "Typed \"hello \"you\"\"")]
    [InlineData("press ctrl+t", "Pressed ctrl+t")]
    [InlineData("wait 300", "Waited 300 ms")]
    [InlineData("done \"all set\"", "all set")]
    [InlineData("open \"Notepad\"", "Opened Notepad")]
    [InlineData("point 10 20 \"Save\"", "Pointed at \"Save\"")]
    [InlineData("box 1 2 3 4", "Drew a box")]
    [InlineData("label 1 2 \"Here\"", "Labelled \"Here\"")]
    [InlineData("frobnicate 1", "frobnicate 1")]
    public void Steps_read_as_plain_words(string line, string words) => Assert.Equal(words, StepWords.For(line));
}

public sealed class EventParserTests
{
    [Fact]
    public void Brain_envelopes_and_client_notes_parse_into_their_records()
    {
        var created = Assert.IsType<SessionCreated>(EventParser.Parse(
            """{"type":"session.created","id":"e","session":"s","ts":1,"data":{"session":"s_1","brain":"b","provider":"openai:x","voice_local":true}}"""));
        Assert.Equal("openai:x", created.Provider);
        Assert.True(created.VoiceLocal);
        Assert.Contains("\"provider\"", created.RawData, StringComparison.Ordinal);

        var batch = Assert.IsType<CommandsBatch>(EventParser.Parse(
            """{"type":"computer.commands","data":{"frame_seq":4,"cmds":[{"cmd_id":"c1","line":"click 1 2"},{"cmd_id":"c2","line":"x","frame_seq":5}]}}"""));
        Assert.Equal(4, batch.Commands[0].FrameSeq); // the batch fills in a missing one
        Assert.Equal(5, batch.Commands[1].FrameSeq);

        var task = Assert.IsType<TaskUpdated>(EventParser.Parse(
            """{"type":"task.updated","data":{"task_id":12,"state":"active","title":"t","notes":"one"}}"""));
        Assert.Equal("12", task.TaskId);
        Assert.Equal(["one"], task.Notes);

        var frame = Assert.IsType<FrameSent>(EventParser.Parse(
            """{"type":"client.frame","seq":3,"display":1,"region":[-1920,0,1920,1080],"frame":[1280,720],"private":false}"""));
        Assert.Equal(-1920, frame.Mapping.X);
        var (x, y) = frame.Mapping.ToGlobal(0, 0);
        Assert.Equal(-1920 + 0.75, x, 6);
        Assert.Equal(0.75, y, 6);

        var acting = Assert.IsType<CommandActing>(EventParser.Parse("""{"type":"client.acting","cmd_id":"c","line":"l","point":[1.5,2.5]}"""));
        Assert.Equal([1.5, 2.5], acting.Point!);
        Assert.Null(Assert.IsType<CommandActing>(EventParser.Parse("""{"type":"client.acting","cmd_id":"c","line":"l","point":null}""")).Point);

        Assert.True(Assert.IsType<HostEnded>(EventParser.Parse("""{"type":"host.ended","exit":"stopped"}""")).StoppedByUser);
        Assert.IsType<EscapePressed>(EventParser.Parse("""{"type":"client.escape"}"""));
        Assert.IsType<UnknownEvent>(EventParser.Parse("""{"type":"ax.query","data":{"query_id":"q"}}"""));
        var safety = Assert.IsType<SafetyUpdate>(EventParser.Parse(
            """{"type":"computer.safety.finished","data":{"cmd_id":"c","outcome":"block","reason":"no","target":{"x":1,"y":2}}}"""));
        Assert.True(safety.Finished);
        Assert.Equal([1.0, 2.0], safety.Target!);
    }
}

public sealed class ShortcutTests
{
    [Theory]
    [InlineData("Ctrl+Space", Shortcut.Control, 0x20u, "Ctrl+Space")]
    [InlineData("ctrl + alt + space", Shortcut.Control | Shortcut.Alt, 0x20u, "Ctrl+Alt+Space")]
    [InlineData("Shift+Win+F", Shortcut.Shift | Shortcut.Win, (uint)'F', "Shift+Win+F")]
    [InlineData("Ctrl+F12", Shortcut.Control, 0x7Bu, "Ctrl+F12")]
    public void Shortcuts_parse_and_print(string text, uint mods, uint key, string printed)
    {
        var s = Shortcut.Parse(text);
        Assert.Equal(new Shortcut(mods, key), s);
        Assert.Equal(printed, s.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("Space")] // a bare key would eat ordinary typing
    [InlineData("Ctrl+Esc")] // Esc twice is the stop gesture
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl+Nope")]
    [InlineData("Ctrl+")]
    public void Refused_shortcuts_are_null(string text) => Assert.Null(Shortcut.Parse(text));

    [Fact]
    public void Two_shortcuts_with_the_same_keys_clash() =>
        Assert.True(Shortcut.Clash(Shortcut.Parse("Ctrl+Space"), Shortcut.Parse("control+space")));

    [Theory]
    [InlineData(Shortcut.Control, 0x20u, "Ctrl+Space")]
    [InlineData(Shortcut.Control | Shortcut.Alt, (uint)'K', "Ctrl+Alt+K")]
    [InlineData(Shortcut.Win | Shortcut.Shift, 0x77u, "Shift+Win+F8")]
    [InlineData(Shortcut.Control, 0xDBu, "Ctrl+[")]
    public void A_recorded_key_press_reads_back_as_the_same_shortcut(uint mods, uint vk, string text)
    {
        var s = Shortcut.FromKey(mods, vk);
        Assert.Equal(text, s.ToString());
        Assert.Equal(s, Shortcut.Parse(text));
    }

    [Theory]
    [InlineData(0u, (uint)'K')] // no modifier
    [InlineData(Shortcut.Control, 0x1Bu)] // Esc
    [InlineData(Shortcut.Control, 0x11u)] // Ctrl alone
    [InlineData(Shortcut.Control, 0x5Bu)] // the Windows key alone (it is '[' as a char)
    [InlineData(Shortcut.Control, 0x60u)] // numpad 0 (it is '`' as a char)
    public void Key_presses_that_cannot_be_shortcuts_are_refused(uint mods, uint vk) => Assert.Null(Shortcut.FromKey(mods, vk));
}

public sealed class BrainLaunchTests
{
    [Fact]
    public void The_brain_gets_only_the_keys_it_needs_and_none_from_the_environment()
    {
        var keys = new MemorySecretStore();
        keys.Set("ANTHROPIC_API_KEY", "sk-ant-secret-anthropic-key");
        keys.Set("OPENAI_API_KEY", "sk-secret-openai-key-123");
        keys.Set("DEEPSEEK_API_KEY", "sk-deepseek-unused-000000");
        var s = new AppSettings { Provider = "anthropic", Model = "", Stt = "openai:gpt-4o-mini-transcribe", SttLanguage = "fr" };
        s.BaseUrls["ollama"] = "http://127.0.0.1:11434/v1";
        var env = new Dictionary<string, string>
        {
            ["PATH"] = "C:\\Windows",
            ["OPENROUTER_API_KEY"] = "from-the-shell",
            ["FREEFALL_OWNER_TOKEN"] = "stale",
            ["PYTHONPATH"] = "C:\\evil",
        };
        var plan = BrainLaunch.Plan(s, keys, "python.exe", "127.0.0.1", 8799, "tok", env);

        Assert.Equal(["-I", "-B", "-u", "-m", "freefall.cli", "serve", "--host", "127.0.0.1", "--port", "8799"], plan.Args.Take(10));
        Assert.Contains("--only-named-hosted", plan.Args);
        Assert.Equal("anthropic:claude-haiku-5-5", plan.Args[plan.Args.ToList().IndexOf("--app-provider") + 1]);
        Assert.Equal("local", plan.Args[plan.Args.ToList().IndexOf("--decider") + 1]);
        Assert.Equal("fr", plan.Args[plan.Args.ToList().IndexOf("--stt-language") + 1]);
        Assert.Equal("sk-ant-secret-anthropic-key", plan.Env["ANTHROPIC_API_KEY"]);
        Assert.Equal("sk-secret-openai-key-123", plan.Env["OPENAI_API_KEY"]); // speech-to-text and Live
        Assert.False(plan.Env.ContainsKey("DEEPSEEK_API_KEY"));
        Assert.False(plan.Env.ContainsKey("OPENROUTER_API_KEY"));
        Assert.False(plan.Env.ContainsKey("PYTHONPATH"));
        Assert.Equal("tok", plan.Env["FREEFALL_OWNER_TOKEN"]);
        Assert.Equal("ANTHROPIC_API_KEY,OPENAI_API_KEY", plan.Env["FREEFALL_APP_KEYS"]);
        Assert.Equal("1", plan.Env["FREEFALL_EXIT_WITH_APP"]);
        Assert.Equal("http://127.0.0.1:11434/v1", plan.Env["FREEFALL_OLLAMA_BASE_URL"]);
        Assert.DoesNotContain(plan.Args, a => a.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public void Voice_that_stays_on_this_pc_never_names_a_hosted_speech_service()
    {
        var s = new AppSettings { Provider = "fake", Stt = "openai:gpt-4o-mini-transcribe", VoiceLocal = true };
        var plan = BrainLaunch.Plan(s, new MemorySecretStore(), "py", "127.0.0.1", 1, "t", new Dictionary<string, string>());
        Assert.Equal("off", plan.Args[plan.Args.ToList().IndexOf("--stt") + 1]);
        Assert.Equal("fake:demo", plan.Args[plan.Args.ToList().IndexOf("--app-provider") + 1]);
    }

    [Fact]
    public void Plain_http_to_another_computer_is_the_settings_choice_not_the_environments()
    {
        var shell = new Dictionary<string, string> { [KeyChecker.AllowCleartextEnv] = "1" };
        var off = BrainLaunch.Plan(new AppSettings(), new MemorySecretStore(), "py", "127.0.0.1", 1, "t", shell);
        Assert.False(off.Env.ContainsKey(KeyChecker.AllowCleartextEnv));
        var on = BrainLaunch.Plan(new AppSettings { AllowCleartextHttp = true }, new MemorySecretStore(), "py", "127.0.0.1", 1, "t",
            new Dictionary<string, string>());
        Assert.Equal("1", on.Env[KeyChecker.AllowCleartextEnv]);
    }

    [Fact]
    public void Owner_tokens_are_fresh_64_hex_digits()
    {
        var a = BrainLaunch.NewOwnerToken();
        Assert.Equal(64, a.Length);
        Assert.Matches("^[0-9a-f]{64}$", a);
        Assert.NotEqual(a, BrainLaunch.NewOwnerToken());
    }

    [Fact]
    public void Python_is_found_in_settings_the_install_or_a_checkout()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool Exists(string p) => files.Contains(Path.GetFullPath(p));
        files.Add(Path.GetFullPath(@"C:\Program Files\Freefall\brain\python\python.exe"));
        Assert.Equal(@"C:\Program Files\Freefall\brain\python\python.exe",
            Path.GetFullPath(PythonLocator.Find(null, @"C:\Program Files\Freefall\app", Exists, _ => null)!));
        files.Clear();
        files.Add(Path.GetFullPath(@"C:\src\freefall\.venv\Scripts\python.exe"));
        files.Add(Path.GetFullPath(@"C:\src\freefall\pyproject.toml"));
        Assert.Equal(@"C:\src\freefall\.venv\Scripts\python.exe",
            PythonLocator.Find(null, @"C:\src\freefall\clients\winui\src\Freefall.App\bin", Exists, _ => null));
        Assert.Null(PythonLocator.Find(@"C:\missing\python.exe", @"C:\x", Exists, _ => null));
    }
}

public sealed class ConsentStoreTests
{
    [Fact]
    public void A_yes_is_kept_per_recipient_and_shared_with_the_command_line_file_format()
    {
        using var dir = new TempDir();
        var store = new ConsentStore(dir.File("client-consent.json"));
        Assert.Null(store.Accepted());
        Assert.True(store.NeedsYes([]), "everything local still needs the first yes");
        store.Accept(["OpenAI"]);
        Assert.False(store.NeedsYes(["OpenAI"]));
        Assert.False(store.NeedsYes([]));
        Assert.Equal(["Google"], store.New(["OpenAI", "Google"]));
        Assert.Contains("\"accepted\"", File.ReadAllText(dir.File("client-consent.json")), StringComparison.Ordinal);
        Assert.Contains("Google is new", ConsentStore.Question(["OpenAI", "Google"], ["Google"], firstTime: false), StringComparison.Ordinal);
    }

    [Fact]
    public void Forgetting_asks_again_before_the_next_session()
    {
        using var dir = new TempDir();
        var store = new ConsentStore(dir.File("client-consent.json"));
        store.Forget(); // nothing to forget yet
        store.Accept(["OpenAI"]);
        store.Forget();
        Assert.Null(store.Accepted());
        Assert.True(store.NeedsYes(["OpenAI"]));
    }
}

public sealed class OnboardingFlowTests
{
    [Fact]
    public void Pages_go_in_order_and_a_restart_resumes_the_saved_one()
    {
        Assert.Equal("agent", OnboardingFlow.Resume(""));
        Assert.Equal("agent", OnboardingFlow.Resume("nonsense"));
        Assert.Equal("voice", OnboardingFlow.Resume("Voice"));
        var seen = new List<string> { OnboardingFlow.Agent };
        for (var s = OnboardingFlow.Next(OnboardingFlow.Agent); s is not null; s = OnboardingFlow.Next(s))
        {
            seen.Add(s);
        }
        Assert.Equal(["agent", "share", "permissions", "voice", "practice"], seen);
        Assert.Null(OnboardingFlow.Back("agent"));
        Assert.Equal("permissions", OnboardingFlow.Back("voice"));
    }

    [Fact]
    public void Skip_is_offered_on_agent_and_voice_only_and_never_passes_a_gate()
    {
        Assert.Equal("share", OnboardingFlow.SkipTarget("agent"));
        Assert.Equal("practice", OnboardingFlow.SkipTarget("voice"));
        Assert.Null(OnboardingFlow.SkipTarget("share"));
        Assert.Null(OnboardingFlow.SkipTarget("permissions"));
        Assert.Null(OnboardingFlow.SkipTarget("practice"));
        Assert.Equal("Step 1 of 3: Agent", OnboardingFlow.Position("share"));
        Assert.Equal("Practice, optional", OnboardingFlow.Position("practice"));
    }
}

public sealed class NoticeTests
{
    [Fact]
    public void Notices_fit_forty_characters_on_whole_words()
    {
        var n = Notice.Error("timeout", new string('x', 10) + " " + string.Join(" ", Enumerable.Repeat("word", 20)));
        Assert.Equal("Took too long, so I stopped", n.Short);
        Assert.Equal("Short enough", Notice.Error("x", "Short enough").Short);
        var fitted = Notice.Fit("one two three four five six seven eight nine ten eleven");
        Assert.True(fitted.Length <= Notice.Limit);
        Assert.EndsWith("…", fitted, StringComparison.Ordinal);
        Assert.Equal("The model refused the key", Notice.Error("model", "HTTP 401 Unauthorized from the provider, check the API key please").Short);
        Assert.Contains("Re-enter the key in Settings > Models.", Notice.Error("model", "HTTP 401 Unauthorized from the provider, check the API key please").Full, StringComparison.Ordinal);
    }

    [Fact]
    public void Reconnect_tries_back_off_then_stop()
    {
        var p = new ReconnectPolicy();
        Assert.Equal(0.5, p.DelayBefore(1));
        Assert.Equal(8, p.DelayBefore(5));
        Assert.Null(p.DelayBefore(6));
    }
}

public sealed class RedactorTests
{
    [Fact]
    public void Keys_headers_and_url_credentials_never_reach_a_log()
    {
        var text = "auth Authorization: Bearer abc.def key sk-proj-abcdefghijklmnopqrstuv url https://user:pw@example.com/x saved=MYSECRETVALUE";
        var scrubbed = Redactor.Scrub(text, ["MYSECRETVALUE"]);
        Assert.DoesNotContain("abc.def", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-abcdefghijklmnopqrstuv", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("user:pw", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("MYSECRETVALUE", scrubbed, StringComparison.Ordinal);
        Assert.Equal("typed \"…\"", Redactor.ForReport("typed \"my secret plan\""));
    }
}

public sealed class SessionOptionsTests
{
    [Fact]
    public void Options_serialize_to_the_ffi_open_config()
    {
        var json = new SessionOptions
        {
            Brain = "ws://127.0.0.1:8765/v1/session",
            Mode = "background",
            Private = "notepad",
            OwnerToken = "t",
            Confirmations = false,
            Capabilities = ["draw"],
        }.ToJson();
        var o = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        Assert.Equal("notepad", (string?)o["private"]);
        Assert.False((bool?)o["confirmations"]);
        Assert.Equal("draw", (string?)o["capabilities"]![0]);
        Assert.Equal(["brain", "mode", "drive_consent", "confirm_wait_s", "capabilities", "overlay", "fake", "private", "owner_token", "confirmations"],
            o.Select(kv => kv.Key));
        Assert.Equal("""{"cmd":"mark_done","cmd_id":"c","ok":false,"error":"draw_limit"}""", SessionCommands.MarkDone("c", false, "draw_limit"));
    }
}
