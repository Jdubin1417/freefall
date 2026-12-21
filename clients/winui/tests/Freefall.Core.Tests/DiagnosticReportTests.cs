using Freefall.Core.Diagnostics;
using Freefall.Core.Settings;

namespace Freefall.Core.Tests;

public sealed class DiagnosticReportTests
{
    const string SavedKey = "sk-proj-THISISASAVEDKEY0123456789";
    const string OddKey = "plainsecretvalue42";

    static DiagnosticFacts Facts(string? problem = null) => new()
    {
        AppVersion = "0.3.0",
        Windows = "Microsoft Windows NT 10.0.26100.0",
        Architecture = "Arm64 (app X64)",
        Runtime = ".NET 10.0.1",
        Mode = "guide",
        CaptureMode = "screen",
        Model = "openrouter:anthropic/claude-haiku-5.5",
        KeySaved = true,
        Connection = "connected",
        BrainUrl = "ws://127.0.0.1:8765/v1/session",
        Verified = true,
        Microphone = "allowed",
        PrivacyNotes = ["full screen is captured", "memory off"],
        LastTask = new DiagnosticTask("done", "guide", 3, 4.25),
        LastProblem = problem,
    };

    [Fact]
    public void The_report_states_the_facts()
    {
        var text = DiagnosticReport.Text(Facts(), [], [SavedKey]);
        var lines = text.Split(Environment.NewLine);
        Assert.Equal("Freefall report (no keys, no request text, no screen content)", lines[0]);
        Assert.Contains("App: 0.3.0", lines);
        Assert.Contains("Windows: Microsoft Windows NT 10.0.26100.0, Arm64 (app X64), .NET 10.0.1", lines);
        Assert.Contains("Mode: guide, capture: screen", lines);
        Assert.Contains("Model: openrouter:anthropic/claude-haiku-5.5, key saved: yes", lines);
        Assert.Contains("Brain: connected at ws://127.0.0.1:8765/v1/session, verified: yes", lines);
        Assert.Contains("Microphone: allowed", lines);
        Assert.Contains("Privacy: full screen is captured; memory off", lines);
        Assert.Contains("Last task: done, guide mode, 3 steps, 4.3 s", lines);
        Assert.Contains("--- brain.log: 0 lines kept, 0 left out ---", lines);
        Assert.Contains("key saved: not needed", DiagnosticReport.Text(Facts() with { KeySaved = null }, [], []), StringComparison.Ordinal);
        Assert.Contains("key saved: no", DiagnosticReport.Text(Facts() with { KeySaved = false }, [], []), StringComparison.Ordinal);
    }

    [Fact]
    public void Keys_requests_and_screen_text_never_reach_the_report()
    {
        string[] log =
        [
            "12:00:01 starting the brain: C:\\Freefall\\brain\\python\\python.exe -I -B -u -m freefall.cli serve (keys: OPENROUTER_API_KEY)",
            "12:00:02 brain listening on ws://127.0.0.1:8765/v1/session",
            "12:00:02 note: speech-to-text deepgram:nova-3 has no key, using deepseek:asr",
            $"12:00:03 request \"book a flight to Paris\" with {SavedKey}",
            "12:00:04 the screen shows: Inbox (3) Dear Sam, your bank PIN is 1234",
            "12:00:05 task 7 done: I opened the bank page and read the PIN 1234",
            "12:00:06 task 8 stopped: Task stopped: the user's mail said hello",
            "12:00:07 task 9 failed",
            $"12:00:08 error: provider refused the key {OddKey} (401)",
            $"12:00:09 WARNING Authorization: Bearer {SavedKey}",
            "12:00:10 provider openai:gpt-6-luna said \"Typing 'my password' now",
        ];
        var text = DiagnosticReport.Text(Facts($"The model refused the key {SavedKey} for \"book a flight\""), log, [SavedKey, OddKey]);
        Assert.DoesNotContain(SavedKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(OddKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Paris", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PIN", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hello", text, StringComparison.Ordinal);
        Assert.DoesNotContain("password", text, StringComparison.Ordinal);
        Assert.DoesNotContain("book a flight", text, StringComparison.Ordinal);
        Assert.Contains("12:00:02 brain listening on ws://127.0.0.1:8765/v1/session", text, StringComparison.Ordinal);
        Assert.Contains("12:00:02 note: speech-to-text deepgram:nova-3 has no key, using deepseek:asr", text, StringComparison.Ordinal);
        Assert.Contains("12:00:05 task 7 done" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("12:00:06 task 8 stopped: Task stopped" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("12:00:07 task 9 failed", text, StringComparison.Ordinal);
        Assert.Contains("12:00:08 error: provider refused the key [key] (401)", text, StringComparison.Ordinal);
        Assert.Contains("12:00:10 provider openai:gpt-6-luna said \"…\"", text, StringComparison.Ordinal);
        Assert.Contains("--- brain.log: 9 lines kept, 2 left out ---", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_traceback_is_kept_and_only_the_last_lines_are()
    {
        var (lines, left) = DiagnosticReport.SafeLines(
        [
            "10:00:00 Traceback (most recent call last):",
            "10:00:00   File \"C:\\x\\freefall\\cli.py\", line 12, in main",
            "10:00:00     run()",
            "10:00:00 ConnectionRefusedError: [WinError 10061] refused",
            "10:00:01 chatter",
        ], []);
        Assert.Equal(4, lines.Count);
        Assert.Equal(1, left);
        Assert.Equal("10:00:00 ConnectionRefusedError: [WinError 10061] refused", lines[3]);

        var many = Enumerable.Range(0, 100).Select(i => $"error: number {i}").ToList();
        var (last, dropped) = DiagnosticReport.SafeLines(many, []);
        Assert.Equal(DiagnosticReport.LogLines, last.Count);
        Assert.Equal("error: number 99", last[^1]);
        Assert.Equal(60, dropped);
    }

    [Fact]
    public void Long_lines_are_cut()
    {
        var line = DiagnosticReport.Scrub("error: " + new string('x', 1000), []);
        Assert.Equal(300, line.Length);
        Assert.EndsWith("…", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null, null, "unknown")]
    [InlineData("Allow", "Allow", null, "allowed")]
    [InlineData("Deny", "Allow", "Allow", "off for this device (Settings > Privacy & security > Microphone)")]
    [InlineData("Allow", "Deny", "Allow", "off for apps (Settings > Privacy & security > Microphone)")]
    [InlineData("Allow", "Allow", "Deny", "off for desktop apps (Settings > Privacy & security > Microphone)")]
    public void The_microphone_switches_are_named(string? device, string? apps, string? desktop, string words) =>
        Assert.Equal(words, PrivacyState.Microphone(device, apps, desktop));

    [Fact]
    public void Privacy_notes_name_settings_never_an_app()
    {
        var notes = DiagnosticReport.PrivacyNotes(new AppSettings { CaptureMode = "app", PrivateApp = "Secret Diary", MemoryOn = true, VoiceLocal = true });
        Assert.Contains("Private mode (one app is captured)", notes);
        Assert.Contains("memory on", notes);
        Assert.Contains("voice stays on this PC", notes);
        Assert.DoesNotContain(notes, n => n.Contains("Diary", StringComparison.Ordinal));
    }

    [Fact]
    public void Saved_keys_are_read_only_to_remove_them()
    {
        var store = new Secrets.MemorySecretStore();
        store.Set("OPENAI_API_KEY", SavedKey);
        store.Set("DEEPGRAM_API_KEY", OddKey);
        Assert.Equal([SavedKey, OddKey], DiagnosticReport.SavedSecrets(store));
    }
}
