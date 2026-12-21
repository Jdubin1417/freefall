using System.Text.Json;
using System.Text.Json.Serialization;

namespace Freefall.Core.History;

/// <summary>One step of a task: a command and how it went.</summary>
public sealed class HistoryStep
{
    public string CmdId { get; set; } = "";
    public string Line { get; set; } = "";
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Via { get; set; }
    /// <summary>See, Send, Think, Act, App, Check, in milliseconds (from clock.report).</summary>
    public double?[] Timings { get; set; } = new double?[6];
}

/// <summary>One finished task, as the History window shows it.</summary>
public sealed class HistoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string TaskId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Request { get; set; } = "";
    public string Mode { get; set; } = "dry-run";
    /// <summary>done or stopped.</summary>
    public string State { get; set; } = "";
    public DateTimeOffset Started { get; set; }
    public DateTimeOffset Ended { get; set; }
    public List<string> Notes { get; set; } = [];
    public List<HistoryStep> Steps { get; set; } = [];
    public string? Answer { get; set; }
    public string? Problem { get; set; }
    public double ConfirmWaitSeconds { get; set; }

    [JsonIgnore]
    public TimeSpan Duration => Ended - Started;
}

/// <summary>
/// Finished tasks in <c>%LOCALAPPDATA%\Freefall\history.json</c>, newest
/// first, at most <see cref="Max"/>. A replay is never recorded.
/// </summary>
public sealed class HistoryStore
{
    public const int Max = 300;
    readonly string _path;
    readonly object _gate = new();
    List<HistoryEntry> _entries;

    public HistoryStore(string path)
    {
        _path = path;
        _entries = Load();
    }

    public event Action? Changed;

    public IReadOnlyList<HistoryEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    List<HistoryEntry> Load()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize(File.ReadAllText(_path), HistoryJson.Default.ListHistoryEntry) ?? []
                : [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public void Add(HistoryEntry e)
    {
        lock (_gate)
        {
            _entries.Insert(0, e);
            if (_entries.Count > Max)
            {
                _entries.RemoveRange(Max, _entries.Count - Max);
            }
            Save();
        }
        Changed?.Invoke();
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries = [];
            Save();
        }
        Changed?.Invoke();
    }

    void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_entries, HistoryJson.Default.ListHistoryEntry));
        File.Move(tmp, _path, overwrite: true);
    }

    /// <summary>Today, Yesterday or Earlier, for grouping.</summary>
    public static string Group(DateTimeOffset when, DateTimeOffset now)
    {
        var day = when.LocalDateTime.Date;
        var today = now.LocalDateTime.Date;
        if (day == today)
        {
            return "Today";
        }
        return day == today.AddDays(-1) ? "Yesterday" : "Earlier";
    }

    /// <summary>The plain-text log of one task (History > Copy log).</summary>
    public static string Log(HistoryEntry e)
    {
        var lines = new List<string>
        {
            $"{e.Title} ({e.State}, {e.Mode}, {e.Steps.Count} actions, {e.Duration.TotalSeconds:0.0} s)",
        };
        lines.AddRange(e.Notes.Select(n => "note: " + n));
        foreach (var s in e.Steps)
        {
            var t = string.Join(" ", s.Timings.Select((v, i) => v is double d && i < TimingNames.Length ? $"{TimingNames[i]} {d:0} ms" : null).Where(x => x is not null));
            lines.Add($"{(s.Ok ? "ok " : "err")} {s.Line}{(s.Error is null ? "" : " -> " + s.Error)}{(t.Length > 0 ? "  [" + t + "]" : "")}");
        }
        if (e.Answer is not null)
        {
            lines.Add("answer: " + e.Answer);
        }
        if (e.Problem is not null)
        {
            lines.Add("problem: " + e.Problem);
        }
        return string.Join(Environment.NewLine, lines);
    }

    public static readonly string[] TimingNames = ["See", "Send", "Think", "Act", "App", "Check"];
}

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(List<HistoryEntry>))]
internal sealed partial class HistoryJson : JsonSerializerContext;
