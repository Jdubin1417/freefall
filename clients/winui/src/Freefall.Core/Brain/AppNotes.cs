using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Freefall.Core.Settings;

namespace Freefall.Core.Brain;

/// <summary>
/// What <c>freefall.cli notes --json</c> prints (src/freefall/cli.py <c>_notes_json</c>):
/// the outcome, the app name the notes are stored under, every app's notes, and
/// whether notes are sent to the model at all.
/// </summary>
public sealed record AppNotesAnswer(
    bool Ok,
    string? Error,
    string? App,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Apps,
    bool Enabled)
{
    /// <summary>App names in the order Settings shows them.</summary>
    public IReadOnlyList<string> AppNames =>
        [.. Apps.Keys.Order(StringComparer.Create(CultureInfo.CurrentCulture, ignoreCase: true))];

    internal static AppNotesAnswer Failed(string error) => new(false, error, null, new Dictionary<string, IReadOnlyList<string>>(), true);
}

/// <summary>
/// Per-app notes: instructions the model follows in one app only (the Mac app's
/// <c>AppNotes</c>). The brain keeps them; Settings > Privacy lists, adds and
/// removes them through <c>&lt;python&gt; -I -B -m freefall.cli notes --json ...</c>.
/// </summary>
public sealed class AppNotes
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    readonly IProcessRunner _runner;
    readonly Func<string?> _python;

    /// <param name="python">The brain's Python, asked on every call (Settings may change it); null when none.</param>
    public AppNotes(IProcessRunner runner, Func<string?> python)
    {
        _runner = runner;
        _python = python;
    }

    /// <summary>The app's notes, on the Python <see cref="BrainService.Python"/> finds for the current settings.</summary>
    public AppNotes(SettingsStore settings, string appDir)
        : this(new ProcessRunner(), () => BrainService.Python(settings.Current, appDir))
    {
    }

    public static readonly IReadOnlyList<string> Module = ["-m", "freefall.cli", "notes", "--json"];

    public static IReadOnlyList<string> ListArguments => BrainCommand.Arguments([.. Module, "list"]);

    // "--" ends the options: an app name or note that starts with "-" is still
    // read as the app or the note, never as an option.
    public static IReadOnlyList<string> AddArguments(string app, string text) => BrainCommand.Arguments([.. Module, "add", "--", app, text]);

    public static IReadOnlyList<string> RemoveArguments(string app) => BrainCommand.Arguments([.. Module, "remove", "--", app]);

    public static IReadOnlyList<string> ClearArguments => BrainCommand.Arguments([.. Module, "clear"]);

    public Task<AppNotesAnswer> ListAsync(CancellationToken ct) => RunAsync(ListArguments, ct);

    /// <summary>Adds a note for <paramref name="app"/>; <see cref="AppNotesAnswer.App"/> is the name it is stored under.</summary>
    public Task<AppNotesAnswer> AddAsync(string app, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(text);
        return RunAsync(AddArguments(app.Trim(), text.Trim()), ct);
    }

    public Task<AppNotesAnswer> RemoveAsync(string app, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);
        return RunAsync(RemoveArguments(app.Trim()), ct);
    }

    public Task<AppNotesAnswer> ClearAsync(CancellationToken ct) => RunAsync(ClearArguments, ct);

    async Task<AppNotesAnswer> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (_python() is not { Length: > 0 } python)
        {
            return AppNotesAnswer.Failed("App notes cannot be read: " + BrainCommand.MissingBrain);
        }
        ProcessResult result;
        try
        {
            result = await _runner.RunAsync(BrainCommand.Request(python, args, Timeout), ct).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return AppNotesAnswer.Failed("App notes cannot be read: the brain's Python did not start. " + BrainCommand.MissingBrain);
        }
        if (result.TimedOut)
        {
            return AppNotesAnswer.Failed($"The brain did not answer within {(int)Timeout.TotalSeconds} s, so app notes were not changed. Try again.");
        }
        return Parse(result.StdOut) ?? AppNotesAnswer.Failed(Unreadable);
    }

    public const string Unreadable = "Freefall could not read the brain's answer about app notes. Check Settings > General, then try again.";

    /// <summary>The last JSON line of the command's output, or null when there is none it can read.</summary>
    public static AppNotesAnswer? Parse(string output)
    {
        if (BrainCommand.LastJsonLine(output ?? "") is not { } line)
        {
            return null;
        }
        try
        {
            var raw = JsonSerializer.Deserialize(line, NotesJson.Default.RawNotes);
            if (raw?.Ok is not { } ok || raw.Enabled is not { } enabled)
            {
                return null;
            }
            var apps = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var (app, notes) in raw.Apps ?? [])
            {
                apps[app] = [.. (notes ?? []).Where(n => n is not null).Select(n => n!)];
            }
            return new AppNotesAnswer(ok, raw.Error, raw.App, apps, enabled);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The apps Settings offers: the given names (the running apps, as the client names
    /// the front app), each once, without Freefall itself, sorted.</summary>
    public static IReadOnlyList<string> Choices(IEnumerable<string?> running, string? own)
    {
        ArgumentNullException.ThrowIfNull(running);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var out_ = new List<string>();
        foreach (var raw in running)
        {
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name) || string.Equals(name, own, StringComparison.OrdinalIgnoreCase) || !seen.Add(name))
            {
                continue;
            }
            out_.Add(name);
        }
        out_.Sort(StringComparer.Create(CultureInfo.CurrentCulture, ignoreCase: true));
        return out_;
    }
}

internal sealed class RawNotes
{
    public bool? Ok { get; set; }
    public string? Error { get; set; }
    public string? App { get; set; }
    public Dictionary<string, List<string?>?>? Apps { get; set; }
    public bool? Enabled { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RawNotes))]
internal sealed partial class NotesJson : JsonSerializerContext;
