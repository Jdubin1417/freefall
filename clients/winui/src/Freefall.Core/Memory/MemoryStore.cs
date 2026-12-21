using System.Text.Json;
using System.Text.Json.Serialization;

namespace Freefall.Core.Memory;

/// <summary>
/// A small local memory of the user's recent tasks and stated preferences,
/// in <c>%USERPROFILE%\.freefall\memory.json</c> (the Mac app's format). It
/// leaves this PC only inside <c>memory.set</c>, to the model the user chose.
/// Opt-in; viewable and clearable in Settings.
/// </summary>
public sealed class MemoryStore
{
    public sealed class Entry
    {
        [JsonPropertyName("text")]
        public string Text { get; set; } = "";

        [JsonPropertyName("at")]
        public DateTimeOffset At { get; set; }
    }

    public sealed class Contents
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = 1;

        [JsonPropertyName("tasks")]
        public List<Entry> Tasks { get; set; } = [];

        [JsonPropertyName("preferences")]
        public List<Entry> Preferences { get; set; } = [];

        [JsonIgnore]
        public bool IsEmpty => Tasks.Count == 0 && Preferences.Count == 0;
    }

    public const int MaxTasks = 12;
    public const int MaxPreferences = 12;
    public const int MaxEntryChars = 200;
    public const int MaxContextChars = 1500;

    readonly string _path;

    public MemoryStore(string path)
    {
        _path = path;
        Current = Load();
    }

    public Contents Current { get; private set; }

    Contents Load()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize(File.ReadAllText(_path), MemoryJson.Default.Contents) ?? new Contents()
                : new Contents();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Contents();
        }
    }

    /// <summary>Record a task the user asked for, plus the preference it states, if any.</summary>
    public void Record(string task, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.Now;
        if (Clean(task) is not string t)
        {
            return;
        }
        Current.Tasks.RemoveAll(e => string.Equals(e.Text, t, StringComparison.OrdinalIgnoreCase));
        Current.Tasks.Insert(0, new Entry { Text = t, At = at });
        if (Current.Tasks.Count > MaxTasks)
        {
            Current.Tasks.RemoveRange(MaxTasks, Current.Tasks.Count - MaxTasks);
        }
        if (StatedPreference(task) is string pref && Clean(pref) is string p)
        {
            Current.Preferences.RemoveAll(e => string.Equals(e.Text, p, StringComparison.OrdinalIgnoreCase));
            Current.Preferences.Insert(0, new Entry { Text = p, At = at });
            if (Current.Preferences.Count > MaxPreferences)
            {
                Current.Preferences.RemoveRange(MaxPreferences, Current.Preferences.Count - MaxPreferences);
            }
        }
        Save();
    }

    public void Clear()
    {
        Current = new Contents();
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Current, MemoryJson.Default.Contents));
        File.Move(tmp, _path, overwrite: true);
    }

    /// <summary>The short context the planner gets ("" when empty).</summary>
    public string Context() => ContextOf(Current);

    public static string ContextOf(Contents c)
    {
        if (c.IsEmpty)
        {
            return "";
        }
        var lines = new List<string>();
        if (c.Preferences.Count > 0)
        {
            lines.Add("Stated preferences: " + string.Join(" | ", c.Preferences.Select(e => e.Text)));
        }
        if (c.Tasks.Count > 0)
        {
            lines.Add("Recent tasks (newest first): " + string.Join(" | ", c.Tasks.Select(e => e.Text)));
        }
        var text = string.Join("\n", lines);
        return text.Length > MaxContextChars ? text[..MaxContextChars] : text;
    }

    static readonly string[] RememberPrefixes = ["remember that ", "remember: ", "remember "];
    static readonly string[] StatementPrefixes = ["i prefer ", "i always ", "i never ", "i like ", "i use ", "call me ", "always ", "never ", "my name is "];

    /// <summary>"Remember that I use Edge", "I prefer dark mode", "always reply in French".</summary>
    public static string? StatedPreference(string text)
    {
        var t = text.Trim();
        var lower = t.ToLowerInvariant();
        foreach (var p in RememberPrefixes)
        {
            if (lower.StartsWith(p, StringComparison.Ordinal))
            {
                return t[p.Length..];
            }
        }
        return StatementPrefixes.Any(p => lower.StartsWith(p, StringComparison.Ordinal)) ? t : null;
    }

    static readonly string[] SecretWords = ["password", "passcode", "api key", "secret", "token"];

    /// <summary>One line, capped, with anything that looks like a key or password dropped.</summary>
    public static string? Clean(string text)
    {
        var lower = text.ToLowerInvariant();
        if (SecretWords.Any(w => lower.Contains(w, StringComparison.Ordinal)))
        {
            return null;
        }
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(w => !LooksSecret(w));
        var t = string.Join(" ", words);
        if (t.Length == 0)
        {
            return null;
        }
        return t.Length > MaxEntryChars ? t[..MaxEntryChars] : t;
    }

    static bool LooksSecret(string w)
    {
        var core = w.Trim(['.', ',', ';', ':', '!', '?', '"', '\'', '(', ')', '[', ']']);
        if (core.Length < 20)
        {
            return false;
        }
        if (!core.All(c => char.IsLetterOrDigit(c) || "-_./+=".Contains(c, StringComparison.Ordinal)))
        {
            return false;
        }
        return core.Any(char.IsDigit) && core.Any(char.IsLetter);
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(MemoryStore.Contents))]
internal sealed partial class MemoryJson : JsonSerializerContext;
