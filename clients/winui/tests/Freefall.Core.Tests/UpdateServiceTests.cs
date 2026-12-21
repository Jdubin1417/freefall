using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Freefall.Core.Brain;
using Freefall.Core.Updates;

namespace Freefall.Core.Tests;

public sealed class UpdateServiceTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ff-updates-" + Guid.NewGuid().ToString("N"));

    public UpdateServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    const string Sha = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";

    // update.py Found.as_json, printed with json.dumps(sort_keys=True).
    static string Available(string version = "0.4.0", string? publisher = "Freefall", string sha = Sha, long size = 123, string? path = null) =>
        "{\"asset\": {\"name\": \"Freefall-windows-x64.msi\", \"publisher\": " + (publisher is null ? "null" : $"\"{publisher}\"") +
        $", \"sha256\": \"{sha}\", \"size\": {size}, \"team_id\": null}}, \"current\": \"0.3.0\", " +
        "\"notes_url\": \"https://github.com/walidboulanouar/freefall/releases/tag/v" + version + "\", \"platform\": \"windows-x64\", " +
        "\"published\": \"2026-12-20T10:00:00Z\", \"releases_url\": \"https://github.com/walidboulanouar/freefall/releases\", " +
        (path is null ? "\"status\": \"available\", " : $"\"path\": {System.Text.Json.JsonSerializer.Serialize(path)}, \"status\": \"downloaded\", ") +
        $"\"tag\": \"v{version}\", \"version\": \"{version}\"}}";

    UpdateService Service(IProcessRunner runner, IInstallerSignature? signature = null, Func<string?>? python = null) =>
        new(runner, python ?? (() => @"C:\Freefall\brain\python\python.exe"), "0.3.0", _dir, signature ?? new FakeSignature());

    [Fact]
    public void An_available_update_is_read_from_the_brain()
    {
        var o = UpdateJsonParser.Parse("warning: something\n" + Available() + "\n", "0.3.0");
        Assert.Equal(UpdateStatus.Available, o.Status);
        Assert.True(o.Available);
        var info = o.Info!;
        Assert.Equal("0.4.0", info.Version);
        Assert.Equal("v0.4.0", info.Tag);
        Assert.Equal("windows-x64", info.Platform);
        Assert.Equal(new UpdateAsset("Freefall-windows-x64.msi", 123, Sha, "Freefall"), info.Asset);
        Assert.Equal("https://github.com/walidboulanouar/freefall/releases/tag/v0.4.0", info.NotesUrl!.ToString());
        Assert.Equal("https://github.com/walidboulanouar/freefall/releases", o.ReleasesUrl!.ToString());
        Assert.Equal("Freefall 0.4.0 is available (you have 0.3.0).", o.Message);
    }

    [Fact]
    public void Other_answers_are_plain_outcomes()
    {
        Assert.Equal(UpdateStatus.UpToDate, UpdateJsonParser.Parse("""{"current": "0.3.0", "message": "Freefall is up to date.", "platform": "windows-x64", "releases_url": "https://x.test/r", "status": "up_to_date"}""", "0.3.0").Status);
        var noKey = UpdateJsonParser.Parse("""{"message": "This build has no update key.", "releases_url": "https://x.test/r", "status": "no_key"}""", "0.3.0");
        Assert.Equal((UpdateStatus.NoKey, "This build has no update key."), (noKey.Status, noKey.Message));
        Assert.Equal("https://x.test/r", noKey.ReleasesUrl!.ToString());
        Assert.Equal(UpdateStatus.NoBuild, UpdateJsonParser.Parse("""{"message": "no build", "status": "no_build", "version": "0.4.0"}""", "0.3.0").Status);
        var error = UpdateJsonParser.Parse("""{"current": "0.3.0", "error": "GitHub is limiting requests right now.", "releases_url": "https://github.com/walidboulanouar/freefall/releases", "status": "error"}""", "0.3.0");
        Assert.Equal((UpdateStatus.Failed, "GitHub is limiting requests right now."), (error.Status, error.Message));
        Assert.NotNull(error.ReleasesUrl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Traceback (most recent call last):")]
    [InlineData("{not json")]
    [InlineData("""{"status": "surprise"}""")]
    [InlineData("""{"status": "available", "version": "0.4.0", "tag": "v0.4.1"}""")]
    public void A_surprise_is_unreadable(string output) =>
        Assert.Equal((UpdateStatus.Failed, UpdateJsonParser.Unreadable), (UpdateJsonParser.Parse(output, "0.3.0").Status, UpdateJsonParser.Parse(output, "0.3.0").Message));

    [Fact]
    public void A_bad_offer_is_refused()
    {
        Assert.Equal(UpdateStatus.Failed, UpdateJsonParser.Parse(Available(sha: "abc"), "0.3.0").Status);
        Assert.Equal(UpdateStatus.Failed, UpdateJsonParser.Parse(Available(sha: Sha.ToUpperInvariant()), "0.3.0").Status);
        Assert.Equal(UpdateStatus.Failed, UpdateJsonParser.Parse(Available(size: 0), "0.3.0").Status);
        Assert.Equal(UpdateStatus.Failed, UpdateJsonParser.Parse(Available().Replace("windows-x64\"", "macos-arm64\"", StringComparison.Ordinal), "0.3.0").Status);
        Assert.Equal(UpdateStatus.Failed, UpdateJsonParser.Parse(Available().Replace("Freefall-windows-x64.msi", "..\\\\evil.msi", StringComparison.Ordinal), "0.3.0").Status);
        var older = UpdateJsonParser.Parse(Available("0.3.0"), "0.3.0");
        Assert.Equal(UpdateStatus.Failed, older.Status);
        Assert.Contains("not be newer", older.Message, StringComparison.Ordinal);
        // A download needs a full path.
        Assert.Equal(UpdateStatus.Failed, UpdateJsonParser.Parse(Available(path: "Freefall-windows-x64.msi"), "0.3.0").Status);
        Assert.Equal(UpdateStatus.Downloaded, UpdateJsonParser.Parse(Available(path: @"C:\u\Freefall-windows-x64.msi"), "0.3.0").Status);
    }

    [Theory]
    [InlineData("0.4.0", "0.3.0", true)]
    [InlineData("1.0.0", "0.99.99", true)]
    [InlineData("0.3.0", "0.3.0", false)]
    [InlineData("0.2.9", "0.3.0", false)]
    [InlineData("v0.4.0", "0.3.0", false)]
    [InlineData("0.4", "0.3.0", false)]
    [InlineData("0.04.0", "0.3.0", false)]
    [InlineData("0.4.0-beta", "0.3.0", false)]
    [InlineData("1234567.0.0", "0.3.0", false)]
    public void Only_a_strictly_newer_version_counts(string candidate, string current, bool newer) =>
        Assert.Equal(newer, UpdateVersion.IsNewer(candidate, current));

    [Fact]
    public void Progress_lines_are_read()
    {
        Assert.Equal((512L, 1024L), UpdateJsonParser.Progress("""{"progress": 512, "total": 1024}"""));
        Assert.Null(UpdateJsonParser.Progress("""{"progress": 1, "total": 0}"""));
        Assert.Null(UpdateJsonParser.Progress("note: update feed is the local test feed"));
        Assert.Null(UpdateJsonParser.Progress("{broken"));
    }

    [Fact]
    public async Task A_check_runs_the_brain_isolated_for_this_platform()
    {
        var runner = new FakeRunner { Output = Available() };
        var outcome = await Service(runner).CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(UpdateStatus.Available, outcome.Status);
        var run = Assert.Single(runner.Runs);
        Assert.Equal(@"C:\Freefall\brain\python\python.exe", run.FileName);
        Assert.Equal(["-I", "-B", "-m", "freefall.cli", "update", "check", "--json", "--current", "0.3.0", "--platform", "windows-x64"], run.Arguments);
        Assert.Equal("1", run.Environment!["PYTHONUNBUFFERED"]);
        Assert.DoesNotContain(run.Environment.Keys, k => k.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task No_brain_or_no_answer_is_a_plain_failure()
    {
        var missing = await Service(new FakeRunner(), python: () => null).CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(UpdateStatus.Failed, missing.Status);
        Assert.Equal(UpdateService.ReleasesPage, missing.ReleasesUrl);

        var slow = await Service(new FakeRunner { TimedOut = true }).CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal("The update check did not finish. Try again later.", slow.Message);
    }

    [Fact]
    public async Task A_download_reports_progress_and_lands_in_the_updates_folder()
    {
        var msi = Path.Combine(_dir, "Freefall-windows-x64.msi");
        File.WriteAllText(msi, "x");
        File.WriteAllText(Path.Combine(_dir, "Freefall-0.2.0.msi"), "old");
        var runner = new FakeRunner
        {
            Output = Available(path: msi),
            StdErr = ["""{"progress": 50, "total": 100}""", "note: something", """{"progress": 100, "total": 100}"""],
        };
        var seen = new List<double>();
        var outcome = await Service(runner).DownloadAsync(new Inline(seen.Add), TestContext.Current.CancellationToken);
        Assert.Equal(UpdateStatus.Downloaded, outcome.Status);
        Assert.Equal(msi, outcome.Info!.Path);
        Assert.Equal([0.5, 1.0], seen);
        Assert.Equal(["-I", "-B", "-m", "freefall.cli", "update", "download", "--json", "--progress", "--current", "0.3.0", "--platform", "windows-x64", "--to", _dir],
            Assert.Single(runner.Runs).Arguments);
        Assert.False(File.Exists(Path.Combine(_dir, "Freefall-0.2.0.msi")));
        Assert.True(File.Exists(msi));
    }

    [Fact]
    public async Task A_download_elsewhere_is_not_used()
    {
        var other = Path.Combine(Path.GetTempPath(), "Freefall-windows-x64.msi");
        var outcome = await Service(new FakeRunner { Output = Available(path: other) }).DownloadAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal(UpdateStatus.Failed, outcome.Status);
    }

    UpdateInfo Downloaded(byte[] content, string? publisher = "Freefall", string? sha = null, long? size = null)
    {
        var path = Path.Combine(_dir, "Freefall-windows-x64.msi");
        File.WriteAllBytes(path, content);
        return new UpdateInfo("0.3.0", "0.4.0", "v0.4.0", null, null, null, "windows-x64",
            new UpdateAsset("Freefall-windows-x64.msi", size ?? content.Length, sha ?? Convert.ToHexStringLower(SHA256.HashData(content)), publisher), path);
    }

    [Fact]
    public async Task A_verified_installer_runs_with_msiexec()
    {
        var info = Downloaded(Encoding.UTF8.GetBytes("an installer"));
        var runner = new FakeRunner();
        var service = Service(runner, new FakeSignature("CN=Freefall, O=Freefall, C=US"));
        using var check = await service.VerifyInstallerAsync(info, TestContext.Current.CancellationToken);
        Assert.True(check.Ok, check.Message);
        Assert.Equal("Freefall", check.Signer);

        // Nothing can change the file while it waits for the user.
        Assert.Throws<IOException>(() => File.WriteAllText(info.Path!, "swapped"));

        Assert.Equal(4242, service.Install(check));
        var start = Assert.Single(runner.Started);
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), start.FileName);
        Assert.Equal(["/i", info.Path!, "/passive", "/norestart"], start.Arguments);
        File.WriteAllText(info.Path!, "free again");
    }

    [Fact]
    public async Task An_installer_that_does_not_match_is_refused()
    {
        var bytes = Encoding.UTF8.GetBytes("an installer");
        var runner = new FakeRunner();
        var service = Service(runner, new FakeSignature("CN=Freefall"));
        var ct = TestContext.Current.CancellationToken;

        using (var c = await service.VerifyInstallerAsync(Downloaded(bytes, sha: Sha), ct))
        {
            Assert.Contains("SHA-256", c.Message, StringComparison.Ordinal);
            Assert.False(c.Ok);
        }
        using (var c = await service.VerifyInstallerAsync(Downloaded(bytes, size: 5), ct))
        {
            Assert.Contains("size", c.Message, StringComparison.Ordinal);
        }
        using (var c = await service.VerifyInstallerAsync(Downloaded(bytes, publisher: null), ct))
        {
            Assert.Contains("names no Windows publisher", c.Message, StringComparison.Ordinal);
        }
        using (var c = await service.VerifyInstallerAsync(Downloaded(bytes) with { Path = null }, ct))
        {
            Assert.False(c.Ok);
            Assert.Throws<InvalidOperationException>(() => service.Install(c));
        }
        using (var c = await Service(runner, new FakeSignature("CN=Someone Else, O=Someone Else")).VerifyInstallerAsync(Downloaded(bytes), ct))
        {
            Assert.Equal("The installer is signed by Someone Else, not by Freefall as the signed update manifest says, so it was not installed.", c.Message);
        }
        using (var c = await Service(runner, new FakeSignature(null, WinTrustSignature.TrustENoSignature)).VerifyInstallerAsync(Downloaded(bytes), ct))
        {
            Assert.Equal("The downloaded installer is not signed, so it was not installed.", c.Message);
        }
        using (var c = await Service(runner, new FakeSignature(null, WinTrustSignature.CryptERevocationOffline)).VerifyInstallerAsync(Downloaded(bytes), ct))
        {
            Assert.Contains("no connection", c.Message, StringComparison.Ordinal);
        }
        Assert.Empty(runner.Started);
    }

    [Theory]
    [InlineData("Freefall", "CN=Freefall, O=Freefall Labs", true)]
    [InlineData("Freefall Labs", "CN=Freefall, O=Freefall Labs", true)]
    [InlineData("CN=Freefall, O=Freefall Labs", "CN=Freefall, O=Freefall Labs", true)]
    [InlineData("freefall", "CN=Freefall, O=Freefall Labs", false)]
    [InlineData("Free", "CN=Freefall, O=Freefall Labs", false)]
    [InlineData("CN=Freefall", "CN=Freefall, O=Freefall Labs", false)]
    [InlineData("Freefall", "CN=Freefall Evil, OU=Freefall", false)]
    [InlineData(" ", "CN=Freefall", false)]
    public void The_signer_must_be_the_manifest_publisher(string publisher, string subject, bool matches) =>
        Assert.Equal(matches, UpdateService.PublisherMatches(publisher, new X500DistinguishedName(subject)));

    [Fact]
    public void Windows_trusts_a_signed_file_and_refuses_an_unsigned_one()
    {
        var verifier = new WinTrustSignature(checkRevocation: false);
        var signed = verifier.Verify(typeof(object).Assembly.Location);
        Assert.True(signed.Trusted, $"0x{signed.Status:X8}");
        Assert.True(UpdateService.PublisherMatches("Microsoft Corporation", signed.Signer!));

        var unsigned = Path.Combine(_dir, "unsigned.msi");
        File.WriteAllBytes(unsigned, RandomNumberGenerator.GetBytes(4096));
        var refused = verifier.Verify(unsigned);
        Assert.False(refused.Trusted);
        Assert.NotEqual(0, refused.Status);
    }

    [Fact]
    public void The_daily_check_runs_at_most_once_a_day_and_only_when_on()
    {
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        Assert.False(UpdateService.ShouldCheck(null, now, enabled: false));
        Assert.True(UpdateService.ShouldCheck(null, now, enabled: true));
        Assert.False(UpdateService.ShouldCheck(now.AddHours(-23), now, enabled: true));
        Assert.True(UpdateService.ShouldCheck(now.AddHours(-24), now, enabled: true));
        Assert.True(UpdateService.ShouldCheck(now.AddHours(2), now, enabled: true)); // the clock went back
    }

    [Fact]
    public async Task The_daily_check_records_when_it_ran()
    {
        var store = new UpdateStateStore(Path.Combine(_dir, "update-state.json"));
        var runner = new FakeRunner { Output = Available() };
        var now = DateTimeOffset.UtcNow;
        Assert.Null(await Service(runner).CheckIfDueAsync(store, enabled: false, now, TestContext.Current.CancellationToken));
        Assert.NotNull(await Service(runner).CheckIfDueAsync(store, enabled: true, now, TestContext.Current.CancellationToken));
        Assert.Null(await Service(runner).CheckIfDueAsync(store, enabled: true, now.AddHours(1), TestContext.Current.CancellationToken));
        Assert.Single(runner.Runs);

        store.Update(s => s.SkippedVersion = "0.4.0");
        var again = new UpdateStateStore(Path.Combine(_dir, "update-state.json")).Current;
        Assert.Equal(now, again.LastCheck);
        Assert.Equal("0.4.0", again.SkippedVersion);
    }

    [Fact]
    public void The_daily_check_only_tells_and_a_user_check_asks()
    {
        var available = UpdateJsonParser.Parse(Available(), "0.3.0");
        Assert.Equal(UpdateNextKind.AskToDownload, UpdateService.Next(available, UpdateTrigger.User).Kind);
        Assert.Equal(UpdateNextKind.NotifyOnly, UpdateService.Next(available, UpdateTrigger.Daily).Kind);
        Assert.Equal(UpdateNextKind.StayQuiet, UpdateService.Next(available, UpdateTrigger.Daily, skippedVersion: "0.4.0").Kind);
        var failed = UpdateOutcome.Failed("nope");
        Assert.Equal(new UpdateNext(UpdateNextKind.TellUser, "nope"), UpdateService.Next(failed, UpdateTrigger.User));
        Assert.Equal(UpdateNextKind.StayQuiet, UpdateService.Next(failed, UpdateTrigger.Daily).Kind);
        Assert.Equal(UpdateNextKind.AskToInstall, UpdateService.Next(UpdateJsonParser.Parse(Available(path: @"C:\x\Freefall-windows-x64.msi"), "0.3.0"), UpdateTrigger.User).Kind);
        Assert.Equal(UpdateService.StopTaskFirst, UpdateService.InstallBlocked(taskRunning: true));
        Assert.Null(UpdateService.InstallBlocked(taskRunning: false));
    }
}

file sealed class FakeRunner : IProcessRunner
{
    public string Output { get; init; } = "";
    public IReadOnlyList<string> StdErr { get; init; } = [];
    public bool TimedOut { get; init; }
    public List<ProcessRequest> Runs { get; } = [];
    public List<ProcessRequest> Started { get; } = [];

    public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
    {
        Runs.Add(request);
        foreach (var line in StdErr)
        {
            request.StdErrLine?.Invoke(line);
        }
        return Task.FromResult(TimedOut ? new ProcessResult(-1, "", "", TimedOut: true) : new ProcessResult(0, Output, string.Join("\n", StdErr)));
    }

    public int Start(ProcessRequest request)
    {
        Started.Add(request);
        return 4242;
    }
}

file sealed class FakeSignature(string? subject = "CN=Freefall", int status = 0) : IInstallerSignature
{
    public AuthenticodeResult Verify(string path) => new(status, subject is null ? null : new X500DistinguishedName(subject));
}

file sealed class Inline(Action<double> report) : IProgress<double>
{
    public void Report(double value) => report(value);
}
