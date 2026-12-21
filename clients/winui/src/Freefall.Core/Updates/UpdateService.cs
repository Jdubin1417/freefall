using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Freefall.Core.Brain;
using Freefall.Core.Settings;

namespace Freefall.Core.Updates;

/// <summary>
/// A verified installer, ready to run. It holds the file open for reading only
/// (nothing can change it) until <see cref="UpdateService.Install"/> starts it,
/// or until it is disposed.
/// </summary>
public sealed class InstallerCheck : IDisposable
{
    FileStream? _lock;

    InstallerCheck(bool ok, string message, UpdateInfo? info, string? path, string? signer, FileStream? fileLock)
    {
        Ok = ok;
        Message = message;
        Info = info;
        Path = path;
        Signer = signer;
        _lock = fileLock;
    }

    internal static InstallerCheck Refuse(string message, UpdateInfo? info) => new(false, message, info, null, null, null);

    internal static InstallerCheck Accept(UpdateInfo info, string path, string signer, FileStream fileLock) =>
        new(true, $"Freefall {info.Version} is ready to install. Its installer is signed by {signer}. Freefall closes while it installs.",
            info, path, signer, fileLock);

    /// <summary>Every check passed: the app may ask the user, then <see cref="UpdateService.Install"/>.</summary>
    public bool Ok { get; }

    /// <summary>Why it was refused, or what the user is about to accept.</summary>
    public string Message { get; }

    public UpdateInfo? Info { get; }

    public string? Path { get; }

    /// <summary>The signer's name (its certificate's CN, else O), for the confirmation.</summary>
    public string? Signer { get; }

    internal void Release()
    {
        _lock?.Dispose();
        _lock = null;
    }

    public void Dispose() => Release();
}

/// <summary>
/// Built-in updates on Windows, as the Mac app's <c>UpdateCheck</c>: the network,
/// the signed manifest and the SHA-256 live in the brain (src/freefall/update.py),
/// which the app runs as <c>&lt;python&gt; -I -B -m freefall.cli update check|download --json</c>
/// and reads one JSON object from. Before anything is installed the app proves the
/// file again itself: its size and SHA-256 against the manifest, and its Authenticode
/// signature (WinVerifyTrust) from the publisher the signed manifest names. Then
/// <c>msiexec /i</c> runs it and the app quits.
/// </summary>
public sealed class UpdateService
{
    /// <summary>The brain's platform id for this client (<c>PLATFORMS</c> in update.py): the x64
    /// installer, which also runs on Windows on Arm.</summary>
    public const string Platform = "windows-x64";

    /// <summary>The public releases page (update.py <c>FEED_REPO</c>), for "View releases" when the brain gave none.</summary>
    public static readonly Uri ReleasesPage = new("https://github.com/walidboulanouar/freefall/releases");

    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(30);

    public const string StopTaskFirst = "Stop the current task first. Freefall closes to install the update.";

    static readonly IReadOnlyList<string> Module = ["-m", "freefall.cli", "update"];

    readonly IProcessRunner _runner;
    readonly Func<string?> _python;
    readonly IInstallerSignature _signatures;

    /// <param name="python">The brain's Python, asked on every call; null when none was found.</param>
    /// <param name="currentVersion">The installed app's version (MAJOR.MINOR.PATCH).</param>
    /// <param name="updatesDir">Where downloads go; default <see cref="AppPaths.Updates"/>.</param>
    public UpdateService(
        IProcessRunner runner,
        Func<string?> python,
        string currentVersion,
        string? updatesDir = null,
        IInstallerSignature? signatures = null)
    {
        _runner = runner;
        _python = python;
        CurrentVersion = currentVersion;
        UpdatesDirectory = System.IO.Path.GetFullPath(updatesDir ?? AppPaths.Updates);
        _signatures = signatures ?? new WinTrustSignature();
    }

    /// <summary>The app's updates, on the Python <see cref="BrainService.Python"/> finds for the current settings.</summary>
    public UpdateService(SettingsStore settings, string appDir, string currentVersion)
        : this(new ProcessRunner(), () => BrainService.Python(settings.Current, appDir), currentVersion)
    {
    }

    public string CurrentVersion { get; }

    public string UpdatesDirectory { get; }

    /// <summary>The version this app was built as (<c>&lt;Version&gt;</c>, without build metadata).</summary>
    public static string AppVersion(Assembly? assembly = null)
    {
        assembly ??= typeof(UpdateService).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var text = informational?.Split('+')[0];
        if (UpdateVersion.TryParse(text, out var v))
        {
            return v.ToString();
        }
        var n = assembly.GetName().Version ?? new Version(0, 0, 0);
        return $"{n.Major}.{n.Minor}.{Math.Max(n.Build, 0)}";
    }

    public static IReadOnlyList<string> CheckArguments(string current) =>
        BrainCommand.Arguments([.. Module, "check", "--json", "--current", current, "--platform", Platform]);

    public static IReadOnlyList<string> DownloadArguments(string current, string dir) =>
        BrainCommand.Arguments([.. Module, "download", "--json", "--progress", "--current", current, "--platform", Platform, "--to", dir]);

    /// <summary>Asks GitHub (through the brain) whether a verified newer release exists.</summary>
    public async Task<UpdateOutcome> CheckAsync(CancellationToken ct)
    {
        var run = await RunAsync(CheckArguments(CurrentVersion), CheckTimeout, null, ct).ConfigureAwait(false);
        return run.Outcome ?? UpdateJsonParser.Parse(run.Output, CurrentVersion);
    }

    /// <summary>The daily check (Settings > General): runs only when <see cref="ShouldCheck"/> says so,
    /// and records when it ran. Null when it was not due.</summary>
    public async Task<UpdateOutcome?> CheckIfDueAsync(UpdateStateStore state, bool enabled, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!ShouldCheck(state.Current.LastCheck, now, enabled))
        {
            return null;
        }
        var outcome = await CheckAsync(ct).ConfigureAwait(false);
        state.Update(s => s.LastCheck = now);
        return outcome;
    }

    /// <summary>
    /// Downloads the installer into <see cref="UpdatesDirectory"/> (the brain checks again, caps
    /// the size and keeps the file only when its SHA-256 matches). <paramref name="progress"/>
    /// gets 0 to 1 as the brain reports it (a <see cref="Progress{T}"/> made on the UI thread
    /// reports there). Older downloads there are removed.
    /// </summary>
    public async Task<UpdateOutcome> DownloadAsync(IProgress<double>? progress, CancellationToken ct)
    {
        void OnLine(string line)
        {
            if (progress is not null && UpdateJsonParser.Progress(line) is { } p)
            {
                progress.Report(Math.Clamp((double)p.Done / p.Total, 0, 1));
            }
        }
        var run = await RunAsync(DownloadArguments(CurrentVersion, UpdatesDirectory), DownloadTimeout, OnLine, ct).ConfigureAwait(false);
        if (run.Outcome is { } failed)
        {
            return failed;
        }
        var outcome = UpdateJsonParser.Parse(run.Output, CurrentVersion);
        if (outcome.Status != UpdateStatus.Downloaded)
        {
            return outcome.Status is UpdateStatus.Available
                ? UpdateOutcome.Failed(UpdateJsonParser.Unreadable, outcome.ReleasesUrl)
                : outcome;
        }
        var info = outcome.Info!;
        if (InUpdatesDirectory(info) is not { } path || !File.Exists(path))
        {
            return UpdateOutcome.Failed("The download is not where Freefall asked for it, so it was not used. Try again.", outcome.ReleasesUrl);
        }
        RemoveOtherDownloads(path);
        return outcome;
    }

    /// <summary>The download's full path when it is the manifest's file, directly in <see cref="UpdatesDirectory"/>.</summary>
    string? InUpdatesDirectory(UpdateInfo info)
    {
        if (info.Path is not { } p || !System.IO.Path.IsPathFullyQualified(p))
        {
            return null;
        }
        var full = System.IO.Path.GetFullPath(p);
        var dir = System.IO.Path.GetDirectoryName(full);
        return dir is not null &&
               string.Equals(dir.TrimEnd('\\', '/'), UpdatesDirectory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(System.IO.Path.GetFileName(full), info.Asset.Name, StringComparison.OrdinalIgnoreCase)
            ? full
            : null;
    }

    void RemoveOtherDownloads(string keep)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(UpdatesDirectory))
            {
                if (!string.Equals(file, keep, StringComparison.OrdinalIgnoreCase) &&
                    (file.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".part", StringComparison.OrdinalIgnoreCase)))
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An old download in use stays until next time.
        }
    }

    /// <summary>
    /// Proves a downloaded update before it is installed: the file is the manifest's, in
    /// <see cref="UpdatesDirectory"/>, an .msi of the manifest's size and SHA-256, and signed
    /// (Authenticode, trusted by Windows) by the publisher the signed manifest names. Anything
    /// else is refused with a plain reason. Dispose the result when not installing.
    /// </summary>
    public async Task<InstallerCheck> VerifyInstallerAsync(UpdateInfo info, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(info);
        const string again = " Download it again, or get it from the releases page.";
        if (!UpdateVersion.IsNewer(info.Version, CurrentVersion))
        {
            return InstallerCheck.Refuse($"The update would not be newer than {CurrentVersion}, so it was not installed.", info);
        }
        if (InUpdatesDirectory(info) is not { } path)
        {
            return InstallerCheck.Refuse("The update has not been downloaded yet.", info);
        }
        if (!path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
        {
            return InstallerCheck.Refuse("This update is not a Windows Installer package (.msi), so Freefall cannot install it. Get it from the releases page.", info);
        }
        if (info.Asset.Publisher is not { } named || string.IsNullOrWhiteSpace(named))
        {
            return InstallerCheck.Refuse(
                "The signed update manifest names no Windows publisher, so the installer's signature cannot be checked and it was not installed. Get it from the releases page.",
                info);
        }
        var publisher = named.Trim();
        FileStream file;
        try
        {
            // Read sharing only: nothing can change or replace the file until it is installed.
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return InstallerCheck.Refuse("The downloaded update cannot be opened." + again, info);
        }
        var keep = false;
        try
        {
            if (file.Length != info.Asset.Size)
            {
                return InstallerCheck.Refuse("The downloaded update is not the size the signed manifest says, so it was not installed." + again, info);
            }
            var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
            if (!string.Equals(digest, info.Asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return InstallerCheck.Refuse("The downloaded update does not match the signed manifest (SHA-256), so it was not installed." + again, info);
            }
            var signature = await Task.Run(() => _signatures.Verify(path), ct).ConfigureAwait(false);
            if (signature.Status != 0 || signature.Signer is not { } signer)
            {
                return InstallerCheck.Refuse(WinTrustSignature.Describe(signature.Status == 0 ? WinTrustSignature.TrustENoSignature : signature.Status), info);
            }
            var name = SignerName(signer);
            if (!PublisherMatches(publisher, signer))
            {
                return InstallerCheck.Refuse(
                    $"The installer is signed by {name}, not by {publisher} as the signed update manifest says, so it was not installed.",
                    info);
            }
            keep = true;
            return InstallerCheck.Accept(info, path, name, file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return InstallerCheck.Refuse("The downloaded update cannot be read." + again, info);
        }
        finally
        {
            if (!keep)
            {
                await file.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The command that installs <paramref name="msi"/>: Windows Installer from System32,
    /// with a progress bar and no restart.</summary>
    public static ProcessRequest InstallCommand(string msi) =>
        new(System.IO.Path.Combine(Environment.SystemDirectory, "msiexec.exe"), ["/i", msi, "/passive", "/norestart"]);

    /// <summary>
    /// Starts the verified installer once the user said yes (and no task runs: <see cref="InstallBlocked"/>).
    /// The app quits right after, so the installer can replace it. Returns the installer's process id.
    /// </summary>
    public int Install(InstallerCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (!check.Ok || check.Path is not { } path)
        {
            throw new InvalidOperationException(check.Message);
        }
        // Windows Installer opens the package itself; the read lock must not stand in its way.
        check.Release();
        return _runner.Start(InstallCommand(path));
    }

    /// <summary>Why not to install now, or null. Installing closes the app: never while a task runs.</summary>
    public static string? InstallBlocked(bool taskRunning) => taskRunning ? StopTaskFirst : null;

    /// <summary>Whether the daily check should ask GitHub now: never when it is off (the default),
    /// else at most once a day (and again when the clock went back).</summary>
    public static bool ShouldCheck(DateTimeOffset? lastCheckUtc, DateTimeOffset now, bool enabled)
    {
        if (!enabled)
        {
            return false;
        }
        return lastCheckUtc is not { } last || now - last >= TimeSpan.FromHours(24) || now < last;
    }

    /// <summary>What the app does with an answer. The daily check only tells the user (and not
    /// about a version they skipped); it never downloads on its own.</summary>
    public static UpdateNext Next(UpdateOutcome outcome, UpdateTrigger trigger, string? skippedVersion = null)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return (outcome.Status, trigger) switch
        {
            (UpdateStatus.Available, UpdateTrigger.User) => new(UpdateNextKind.AskToDownload),
            (UpdateStatus.Available, UpdateTrigger.Daily) when outcome.Info?.Version == skippedVersion => new(UpdateNextKind.StayQuiet),
            (UpdateStatus.Available, UpdateTrigger.Daily) => new(UpdateNextKind.NotifyOnly, outcome.Message),
            (UpdateStatus.Downloaded, _) => new(UpdateNextKind.AskToInstall),
            (_, UpdateTrigger.User) => new(UpdateNextKind.TellUser, outcome.Message),
            _ => new(UpdateNextKind.StayQuiet),
        };
    }

    /// <summary>
    /// Whether a certificate subject is the publisher the manifest names: a full distinguished
    /// name ("CN=..., O=...") must equal the subject; a plain name must equal its CN or O exactly.
    /// </summary>
    public static bool PublisherMatches(string publisher, X500DistinguishedName subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var p = (publisher ?? "").Trim();
        if (p.Length == 0)
        {
            return false;
        }
        if (p.Contains('=', StringComparison.Ordinal))
        {
            try
            {
                return string.Equals(new X500DistinguishedName(p).Name, subject.Name, StringComparison.Ordinal);
            }
            catch (CryptographicException)
            {
                return false;
            }
        }
        return Names(subject, CommonName).Concat(Names(subject, Organization)).Any(n => string.Equals(n, p, StringComparison.Ordinal));
    }

    const string CommonName = "2.5.4.3";
    const string Organization = "2.5.4.10";

    static IEnumerable<string> Names(X500DistinguishedName subject, string oid) =>
        subject.EnumerateRelativeDistinguishedNames()
            .Where(r => !r.HasMultipleElements && r.GetSingleElementType().Value == oid)
            .Select(r => r.GetSingleElementValue())
            .OfType<string>();

    /// <summary>The certificate's CN, else its O, else the whole subject.</summary>
    public static string SignerName(X500DistinguishedName subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        return Names(subject, CommonName).FirstOrDefault() ?? Names(subject, Organization).FirstOrDefault() ?? subject.Name;
    }

    async Task<(string Output, UpdateOutcome? Outcome)> RunAsync(
        IReadOnlyList<string> args, TimeSpan timeout, Action<string>? stderrLine, CancellationToken ct)
    {
        var download = args.Contains("download");
        if (_python() is not { Length: > 0 } python)
        {
            return ("", UpdateOutcome.Failed("Freefall cannot check for updates: " + BrainCommand.MissingBrain, ReleasesPage));
        }
        ProcessResult result;
        try
        {
            result = await _runner.RunAsync(BrainCommand.Request(python, args, timeout, stderrLine), ct).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return ("", UpdateOutcome.Failed("Freefall cannot check for updates: the brain's Python did not start. " + BrainCommand.MissingBrain, ReleasesPage));
        }
        if (result.TimedOut)
        {
            return ("", UpdateOutcome.Failed(
                download ? "The download did not finish. Try again later." : "The update check did not finish. Try again later.",
                ReleasesPage));
        }
        return (result.StdOut, null);
    }
}
