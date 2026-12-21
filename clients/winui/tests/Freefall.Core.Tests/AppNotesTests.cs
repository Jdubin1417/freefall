using Freefall.Core.Brain;

namespace Freefall.Core.Tests;

public sealed class AppNotesTests
{
    // cli.py _notes_json: json.dumps(out, ensure_ascii=True).
    const string Listed = """{"ok": true, "error": null, "app": null, "apps": {"zed": ["Use tabs"], "Mail": ["Sign emails with Best, Sam", "Caf\u00e9 hours"], "excel": []}, "enabled": true}""";

    static readonly string[] Prefix = ["-I", "-B", "-m", "freefall.cli", "notes", "--json"];

    [Fact]
    public void The_answer_is_read_from_the_last_json_line()
    {
        var a = AppNotes.Parse("note: something first\r\n" + Listed + "\r\n");
        Assert.NotNull(a);
        Assert.True(a.Ok);
        Assert.True(a.Enabled);
        Assert.Null(a.Error);
        Assert.Equal(["Sign emails with Best, Sam", "Café hours"], a.Apps["Mail"]);
        Assert.Empty(a.Apps["excel"]);
        Assert.Equal(["excel", "Mail", "zed"], a.AppNames);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Traceback (most recent call last):")]
    [InlineData("{broken")]
    [InlineData("""{"apps": {}}""")]
    public void A_surprise_is_no_answer(string output) => Assert.Null(AppNotes.Parse(output));

    [Fact]
    public async Task Adding_passes_the_app_and_note_after_the_end_of_options()
    {
        var runner = new NotesRunner("""{"ok": true, "error": null, "app": "Mail", "apps": {"Mail": ["-be brief"]}, "enabled": false}""");
        var notes = new AppNotes(runner, () => @"C:\py\python.exe");
        var a = await notes.AddAsync(" Mail ", "-be brief", TestContext.Current.CancellationToken);
        Assert.Equal("Mail", a.App);
        Assert.False(a.Enabled);
        var run = Assert.Single(runner.Runs);
        Assert.Equal(@"C:\py\python.exe", run.FileName);
        Assert.Equal([.. Prefix, "add", "--", "Mail", "-be brief"], run.Arguments);
        Assert.Equal(Settings.AppPaths.UserData, run.WorkingDirectory);
    }

    [Fact]
    public async Task List_remove_and_clear_run_their_commands()
    {
        var runner = new NotesRunner(Listed);
        var notes = new AppNotes(runner, () => @"C:\py\python.exe");
        var ct = TestContext.Current.CancellationToken;
        await notes.ListAsync(ct);
        await notes.RemoveAsync("-Mail", ct);
        await notes.ClearAsync(ct);
        Assert.Equal([.. Prefix, "list"], runner.Runs[0].Arguments);
        Assert.Equal([.. Prefix, "remove", "--", "-Mail"], runner.Runs[1].Arguments);
        Assert.Equal([.. Prefix, "clear"], runner.Runs[2].Arguments);
    }

    [Fact]
    public async Task A_refusal_keeps_the_brain_words_and_what_is_stored()
    {
        var runner = new NotesRunner("""{"ok": false, "error": "no notes for Zed", "app": null, "apps": {"Mail": ["x"]}, "enabled": true}""", exitCode: 1);
        var a = await new AppNotes(runner, () => "python.exe").RemoveAsync("Zed", TestContext.Current.CancellationToken);
        Assert.False(a.Ok);
        Assert.Equal("no notes for Zed", a.Error);
        Assert.Equal(["Mail"], a.AppNames);
    }

    [Fact]
    public async Task No_brain_no_answer_or_a_slow_one_is_a_plain_error()
    {
        var ct = TestContext.Current.CancellationToken;
        var missing = await new AppNotes(new NotesRunner(Listed), () => null).ListAsync(ct);
        Assert.False(missing.Ok);
        Assert.Contains("brain is missing", missing.Error, StringComparison.Ordinal);

        var garbage = await new AppNotes(new NotesRunner("usage: freefall ..."), () => "python.exe").ListAsync(ct);
        Assert.Equal(AppNotes.Unreadable, garbage.Error);

        var slow = await new AppNotes(new NotesRunner(Listed) { TimedOut = true }, () => "python.exe").ListAsync(ct);
        Assert.False(slow.Ok);
        Assert.Contains("did not answer", slow.Error, StringComparison.Ordinal);
        Assert.Empty(slow.Apps);
    }

    [Fact]
    public void Choices_are_each_app_once_without_freefall()
    {
        Assert.Equal(["Excel", "Mail", "notepad"], AppNotes.Choices(["Mail", null, " Excel ", "mail", "Freefall", "", "notepad"], "Freefall"));
    }

    [Fact]
    public async Task The_process_runner_reads_both_streams_and_kills_a_slow_command()
    {
        var runner = new ProcessRunner();
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var lines = new List<string>();
        var ct = TestContext.Current.CancellationToken;
        var done = await runner.RunAsync(new ProcessRequest(cmd, ["/d", "/c", "echo {1}& echo progress 1>&2& exit 3"])
        {
            StdErrLine = l => { lock (lines) { lines.Add(l.Trim()); } },
        }, ct);
        Assert.False(done.TimedOut);
        Assert.Equal(3, done.ExitCode);
        Assert.Equal("{1}", BrainCommand.LastJsonLine(done.StdOut));
        Assert.Equal(["progress"], lines);

        var slow = await runner.RunAsync(new ProcessRequest(cmd, ["/d", "/c", "ping -n 30 127.0.0.1 >nul"]) { Timeout = TimeSpan.FromMilliseconds(300) }, ct);
        Assert.True(slow.TimedOut);

        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() =>
            runner.RunAsync(new ProcessRequest(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe"), []), ct));
    }

    [Fact]
    public void Commands_get_no_model_key()
    {
        var env = BrainCommand.Environment(new System.Collections.Hashtable
        {
            ["PATH"] = @"C:\Windows",
            ["OPENAI_API_KEY"] = "sk-x",
            ["Some_Api_Key"] = "y",
            [BrainLaunch.OwnerTokenEnv] = "t",
        });
        Assert.Equal(@"C:\Windows", env["PATH"]);
        Assert.False(env.ContainsKey("OPENAI_API_KEY"));
        Assert.False(env.ContainsKey("Some_Api_Key"));
        Assert.False(env.ContainsKey(BrainLaunch.OwnerTokenEnv));
        Assert.Equal("utf-8", env["PYTHONIOENCODING"]);
    }
}

file sealed class NotesRunner(string output, int exitCode = 0) : IProcessRunner
{
    public bool TimedOut { get; init; }

    public List<ProcessRequest> Runs { get; } = [];

    public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
    {
        Runs.Add(request);
        return Task.FromResult(TimedOut ? new ProcessResult(-1, "", "", TimedOut: true) : new ProcessResult(exitCode, output, ""));
    }

    public int Start(ProcessRequest request) => throw new NotSupportedException();
}
