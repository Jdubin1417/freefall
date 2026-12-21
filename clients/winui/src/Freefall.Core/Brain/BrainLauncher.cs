using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using Freefall.Core.Diagnostics;
using Freefall.Core.Interop;
using Freefall.Core.Providers;
using Freefall.Core.Secrets;
using Freefall.Core.Settings;

namespace Freefall.Core.Brain;

/// <summary>How the app starts its brain: the command, its environment, where it runs.</summary>
public sealed record LaunchPlan(
    string Python,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env,
    IReadOnlyList<string> KeyNames,
    string WorkingDirectory);

/// <summary>
/// Starts and owns the brain the app talks to, as the Mac app's
/// <c>BrainLaunch</c>: the model the user picked as <c>--app-provider</c>, only
/// the keys it needs (from Credential Manager, child process only), a fresh
/// owner token, and <c>FREEFALL_EXIT_WITH_APP</c> so the brain quits when the
/// app closes its stdin, even if the app crashes.
/// </summary>
public static class BrainLaunch
{
    public const string OwnerTokenEnv = "FREEFALL_OWNER_TOKEN";

    /// <summary>32 random bytes as 64 hex digits; kept in memory only.</summary>
    public static string NewOwnerToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>A model key the app's own environment may carry (any <c>*_API_KEY</c>, or a
    /// name the app stores): never passed on, so only the keys the user saved in Freefall reach its brain.</summary>
    public static bool IsInheritedKey(string name)
    {
        var upper = name.ToUpperInvariant();
        return upper.EndsWith("_API_KEY", StringComparison.Ordinal) || ProviderCatalog.KeyEnvs.Contains(upper);
    }

    public static LaunchPlan Plan(
        AppSettings s,
        ISecretStore secrets,
        string python,
        string host,
        int port,
        string ownerToken,
        IReadOnlyDictionary<string, string> baseEnv)
    {
        var args = new List<string> { "-I", "-B", "-u", "-m", "freefall.cli", "serve", "--host", host, "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        args.AddRange(["--app-provider", s.ProviderSpec]);
        // A hosted safety check or speech-to-text only when the user named one.
        args.Add("--only-named-hosted");
        var decider = string.IsNullOrWhiteSpace(s.Decider) ? "local" : s.Decider.Trim();
        args.AddRange(["--decider", decider]);
        var stt = string.IsNullOrWhiteSpace(s.Stt) ? "off" : s.Stt.Trim();
        if (s.VoiceLocal && ProviderCatalog.SpecKey(stt) is not null)
        {
            stt = "off"; // speech stays on this PC
        }
        args.AddRange(["--stt", stt]);
        if (!string.IsNullOrWhiteSpace(s.SttLanguage))
        {
            args.AddRange(["--stt-language", s.SttLanguage.Trim()]);
        }

        var env = baseEnv
            .Where(kv => !IsInheritedKey(kv.Key) && !string.Equals(kv.Key, OwnerTokenEnv, StringComparison.OrdinalIgnoreCase))
            .Where(kv => !kv.Key.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        var given = new List<string>();
        foreach (var name in ProviderCatalog.BrainKeys(s.Provider, s.LiveProvider, decider, stt))
        {
            if (secrets.Get(name) is { Length: > 0 } value)
            {
                env[name] = value;
                given.Add(name);
            }
        }
        given.Sort(StringComparer.Ordinal);
        foreach (var (vendor, url) in s.BaseUrls)
        {
            if (!string.IsNullOrWhiteSpace(url))
            {
                env[$"FREEFALL_{vendor.ToUpperInvariant().Replace('-', '_')}_BASE_URL"] = url.Trim();
            }
        }
        env[OwnerTokenEnv] = ownerToken;
        env["FREEFALL_APP_KEYS"] = string.Join(",", given);
        env["FREEFALL_EXIT_WITH_APP"] = "1";
        // Settings > Models decides, not whatever the app's environment carries.
        env.Remove(KeyChecker.AllowCleartextEnv);
        if (s.AllowCleartextHttp)
        {
            env[KeyChecker.AllowCleartextEnv] = "1";
        }
        env["PYTHONUNBUFFERED"] = "1";
        env["PYTHONIOENCODING"] = "utf-8";
        return new LaunchPlan(python, args, env, given, AppPaths.UserData);
    }
}

/// <summary>A brain the app started. Disposing it stops the brain.</summary>
public sealed class StartedBrain : IDisposable
{
    readonly Process _process;
    readonly BrainLog _log;
    readonly List<string> _tail = [];
    readonly object _gate = new();

    StartedBrain(Process process, BrainLog log, string url, string? ownerToken)
    {
        _process = process;
        _log = log;
        Url = url;
        OwnerToken = ownerToken;
    }

    public string Url { get; }

    /// <summary>The token this brain must prove; null for a brain the app did not start.</summary>
    public string? OwnerToken { get; }

    public int ProcessId => _process.Id;

    public bool HasExited => _process.HasExited;

    /// <summary>Raised (on a thread-pool thread) when the brain exits on its own.</summary>
    public event Action<string>? Exited;

    /// <summary>The brain's notes so far (a missing key, the checker it fell back to).</summary>
    public IReadOnlyList<string> Notes
    {
        get
        {
            lock (_gate)
            {
                return [.. _tail.Where(l => l.StartsWith("note:", StringComparison.Ordinal))];
            }
        }
    }

    /// <summary>The last lines it printed, scrubbed.</summary>
    public IReadOnlyList<string> Tail
    {
        get
        {
            lock (_gate)
            {
                return [.. _tail];
            }
        }
    }

    internal static StartedBrain Start(LaunchPlan plan, string url, string ownerToken, BrainLog log)
    {
        var psi = new ProcessStartInfo(plan.Python)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = plan.WorkingDirectory,
        };
        foreach (var a in plan.Args)
        {
            psi.ArgumentList.Add(a);
        }
        psi.Environment.Clear();
        foreach (var (k, v) in plan.Env)
        {
            psi.Environment[k] = v;
        }
        Directory.CreateDirectory(plan.WorkingDirectory);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var secrets = plan.KeyNames.Select(k => plan.Env[k]).Append(ownerToken).ToArray();
        var brain = new StartedBrain(process, log, url, ownerToken);
        process.OutputDataReceived += (_, e) => brain.Line(e.Data, secrets);
        process.ErrorDataReceived += (_, e) => brain.Line(e.Data, secrets);
        process.Exited += (_, _) => brain.OnExited();
        log.Write(Diagnostics.Redactor.Scrub($"starting the brain: {plan.Python} {string.Join(' ', plan.Args)} (keys: {string.Join(", ", plan.KeyNames)})"));
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return brain;
    }

    void Line(string? line, string[] secrets)
    {
        if (line is null)
        {
            return;
        }
        line = Redactor.Scrub(line, secrets);
        _log.Write(line);
        lock (_gate)
        {
            _tail.Add(line);
            if (_tail.Count > 200)
            {
                _tail.RemoveAt(0);
            }
        }
    }

    bool _stopping;

    void OnExited()
    {
        var code = SafeExitCode();
        _log.Write($"the brain exited ({code})");
        if (!_stopping)
        {
            Exited?.Invoke($"the brain exited ({code}).{Printed()}");
        }
    }

    string SafeExitCode()
    {
        try
        {
            return $"exit code {_process.ExitCode}";
        }
        catch (InvalidOperationException)
        {
            return "unknown exit";
        }
    }

    /// <summary>What it printed, for an error.</summary>
    public string Printed()
    {
        var tail = Tail;
        return tail.Count == 0 ? " It printed nothing." : " Its output:\n" + string.Join("\n", tail.TakeLast(20).Select(l => "brain: " + l));
    }

    /// <summary>Wait until it listens on <paramref name="port"/>, or fail with its output.</summary>
    internal async Task WaitListeningAsync(string host, int port, TimeSpan wait, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_process.HasExited)
            {
                throw new BrainException($"the brain exited ({SafeExitCode()}) before it listened on {host}:{port}.{Printed()}");
            }
            if (await Listening(host, port, ct).ConfigureAwait(false))
            {
                return;
            }
            if (DateTime.UtcNow > deadline)
            {
                Dispose();
                throw new BrainException($"the brain did not listen on {host}:{port} within {(int)wait.TotalSeconds} s, so it was stopped.{Printed()}");
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    static async Task<bool> Listening(string host, int port, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(300);
        try
        {
            await tcp.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Close its stdin (it exits with the app), then make sure it is gone.</summary>
    public void Dispose()
    {
        if (_stopping)
        {
            return;
        }
        _stopping = true;
        try
        {
            if (!_process.HasExited)
            {
                _process.StandardInput.Close();
                if (!_process.WaitForExit(3000))
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(2000);
                }
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            // Already gone.
        }
        _process.Dispose();
    }
}

public sealed class BrainException(string message) : Exception(message);

/// <summary>
/// The brain's log: <c>%LOCALAPPDATA%\Freefall\Logs\brain.log</c> and three
/// earlier runs (brain.1.log ...), every line scrubbed of keys.
/// </summary>
public sealed class BrainLog
{
    readonly string _path;
    readonly object _gate = new();

    public BrainLog(string? dir = null)
    {
        dir ??= AppPaths.Logs;
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "brain.log");
        Rotate(dir);
    }

    public string FilePath => _path;

    static void Rotate(string dir)
    {
        try
        {
            for (var i = 3; i >= 1; i--)
            {
                var from = i == 1 ? Path.Combine(dir, "brain.log") : Path.Combine(dir, $"brain.{i - 1}.log");
                var to = Path.Combine(dir, $"brain.{i}.log");
                if (File.Exists(from))
                {
                    File.Move(from, to, overwrite: true);
                }
            }
        }
        catch (IOException)
        {
            // Another Freefall holds the log; keep appending.
        }
    }

    public void Write(string line)
    {
        lock (_gate)
        {
            try
            {
                File.AppendAllText(_path, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}");
            }
            catch (IOException)
            {
                // A log that cannot be written must not stop the brain.
            }
        }
    }

    /// <summary>The last lines of this run's log, for a report.</summary>
    public IReadOnlyList<string> LastLines(int n)
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(_path) ? [.. File.ReadLines(_path).TakeLast(n)] : [];
            }
            catch (IOException)
            {
                return [];
            }
        }
    }
}

/// <summary>Finds or starts the brain at the URL in Settings.</summary>
public sealed class BrainService(INativeClient native, ISecretStore secrets, BrainLog log, string appDir) : Session.IBrainProvider, IDisposable
{
    StartedBrain? _started;

    public StartedBrain? Started => _started;

    /// <summary>The python the brain runs on, or null when none was found.</summary>
    public static string? Python(AppSettings s, string appDir) => PythonLocator.Find(s.BrainPython, appDir);

    /// <summary>
    /// The brain to connect to: (url, owner token). Starts the app's own brain
    /// when nothing listens at the asked URL (or the next free port when
    /// another program holds it); a Freefall brain someone else runs is used
    /// as it is, unverified.
    /// </summary>
    public async Task<(string Url, string? OwnerToken, IReadOnlyList<string> Notes)> EnsureAsync(AppSettings s, CancellationToken ct)
    {
        if (_started is { HasExited: false } running)
        {
            return (running.Url, running.OwnerToken, running.Notes);
        }
        Stop();
        var place = native.PlaceBrain(s.BrainUrl);
        if (place.Error is not null)
        {
            throw new BrainException(place.Error);
        }
        if (!place.Start)
        {
            log.Write($"using the Freefall brain already at {place.Url} (not started by this app)");
            return (place.Url, null, []);
        }
        if (!s.AutoStartBrain)
        {
            throw new BrainException($"nothing answers at {s.BrainUrl}, and starting the brain is off in Settings > General.");
        }
        var python = Python(s, appDir)
            ?? throw new BrainException("no brain found: Freefall's own brain is missing. Reinstall Freefall, or pick a Python with the brain installed in Settings > General.");
        var uri = new Uri(place.Url);
        var token = BrainLaunch.NewOwnerToken();
        var baseEnv = Environment.GetEnvironmentVariables()
            .Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "", StringComparer.OrdinalIgnoreCase);
        var plan = BrainLaunch.Plan(s, secrets, python, uri.Host, uri.Port, token, baseEnv);
        var notes = new List<string>();
        if (place.Moved is not null)
        {
            notes.Add(place.Moved);
        }
        var brain = StartedBrain.Start(plan, place.Url, token, log);
        try
        {
            await brain.WaitListeningAsync(uri.Host, uri.Port, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        }
        catch
        {
            brain.Dispose();
            throw;
        }
        _started = brain;
        notes.AddRange(brain.Notes);
        return (place.Url, token, notes);
    }

    /// <summary>Stop the app's brain (settings changed, or the app quits).</summary>
    public void Stop()
    {
        _started?.Dispose();
        _started = null;
    }

    public void Dispose() => Stop();
}
