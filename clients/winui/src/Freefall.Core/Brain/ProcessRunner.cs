using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Freefall.Core.Settings;

namespace Freefall.Core.Brain;

/// <summary>A command to run: the program, its arguments, and how long it may take.</summary>
public sealed record ProcessRequest(string FileName, IReadOnlyList<string> Arguments)
{
    /// <summary>Killed (with its children) after this long.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The whole environment of the child; null inherits the app's.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    public string? WorkingDirectory { get; init; }

    /// <summary>Each line it prints on stderr, as it comes (on a thread-pool thread).</summary>
    public Action<string>? StdErrLine { get; init; }
}

/// <summary>How a command ended. <see cref="TimedOut"/>: it was killed, and the rest is empty.</summary>
public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut = false);

/// <summary>Runs the brain's one-shot commands (<c>update</c>, <c>notes</c>, a <c>-c</c> one-liner)
/// and starts an installer; a fake in tests.</summary>
public interface IProcessRunner
{
    /// <summary>Runs to the end (or the timeout). Throws <see cref="Win32Exception"/> when the
    /// program cannot start, <see cref="OperationCanceledException"/> when cancelled.</summary>
    Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct);

    /// <summary>Starts a program and does not wait for it. Returns its process id.</summary>
    int Start(ProcessRequest request);
}

/// <summary>Runs commands with <see cref="Process"/>: no window, stdin closed at once,
/// stdout and stderr read as UTF-8 (each kept up to <see cref="MaxOutputChars"/>).</summary>
public sealed class ProcessRunner : IProcessRunner
{
    public const int MaxOutputChars = 4 * 1024 * 1024;

    public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var psi = StartInfo(request);
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        using var process = new Process { StartInfo = psi };
        process.Start();
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // It already exited.
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(request.Timeout);
        var stdout = ReadAllAsync(process.StandardOutput, limit.Token);
        var stderr = ReadLinesAsync(process.StandardError, request.StdErrLine, limit.Token);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            var errors = await stderr.ConfigureAwait(false);
            return new ProcessResult(process.ExitCode, output, errors);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            await Settle(stdout, stderr).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new ProcessResult(-1, "", "", TimedOut: true);
        }
    }

    public int Start(ProcessRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var process = Process.Start(StartInfo(request))
            ?? throw new InvalidOperationException($"{Path.GetFileName(request.FileName)} did not start.");
        return process.Id;
    }

    static ProcessStartInfo StartInfo(ProcessRequest request)
    {
        var psi = new ProcessStartInfo(request.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in request.Arguments)
        {
            psi.ArgumentList.Add(a);
        }
        if (request.WorkingDirectory is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            psi.WorkingDirectory = dir;
        }
        if (request.Environment is { } env)
        {
            psi.Environment.Clear();
            foreach (var (k, v) in env)
            {
                psi.Environment[k] = v;
            }
        }
        return psi;
    }

    static async Task<string> ReadAllAsync(StreamReader reader, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int n;
        while ((n = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            if (text.Length < MaxOutputChars)
            {
                text.Append(buffer, 0, Math.Min(n, MaxOutputChars - text.Length));
            }
        }
        return text.ToString();
    }

    static async Task<string> ReadLinesAsync(StreamReader reader, Action<string>? each, CancellationToken ct)
    {
        var text = new StringBuilder();
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            each?.Invoke(line);
            if (text.Length < MaxOutputChars)
            {
                text.Append(line).Append('\n');
            }
        }
        return text.ToString();
    }

    static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Already gone.
        }
    }

    static async Task Settle(params Task[] readers)
    {
        foreach (var t in readers)
        {
            try
            {
                await t.ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // The pipe closed with the process.
            }
        }
    }
}

/// <summary>How the app runs the brain's one-shot commands: its own Python, isolated
/// (<c>-I -B</c>), from <see cref="AppPaths.UserData"/> as the brain itself runs, with
/// no model key in the environment (none of these commands needs one).</summary>
public static class BrainCommand
{
    /// <summary><c>-I -B</c> and then <paramref name="args"/>.</summary>
    public static IReadOnlyList<string> Arguments(params string[] args) => ["-I", "-B", .. args];

    /// <summary>The app's environment without keys or an owner token, UTF-8 and unbuffered.</summary>
    public static IReadOnlyDictionary<string, string> Environment(IDictionary? baseEnv = null)
    {
        baseEnv ??= System.Environment.GetEnvironmentVariables();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in baseEnv)
        {
            if (e.Key is string k && !BrainLaunch.IsInheritedKey(k) &&
                !string.Equals(k, BrainLaunch.OwnerTokenEnv, StringComparison.OrdinalIgnoreCase))
            {
                env[k] = e.Value as string ?? "";
            }
        }
        env["PYTHONUNBUFFERED"] = "1";
        env["PYTHONIOENCODING"] = "utf-8";
        return env;
    }

    public static ProcessRequest Request(string python, IReadOnlyList<string> args, TimeSpan timeout, Action<string>? stderrLine = null) =>
        new(python, args)
        {
            Timeout = timeout,
            Environment = Environment(),
            WorkingDirectory = AppPaths.UserData,
            StdErrLine = stderrLine,
        };

    /// <summary>The last line of <paramref name="output"/> that starts with <c>{</c> (anything
    /// printed before it, such as a warning, is skipped), or null.</summary>
    public static string? LastJsonLine(string output) =>
        output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{'));

    public const string MissingBrain =
        "Freefall's brain is missing. Reinstall Freefall, or pick a Python with the brain installed in Settings > General.";
}
