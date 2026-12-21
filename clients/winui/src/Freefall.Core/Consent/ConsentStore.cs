using System.Text.Json;

namespace Freefall.Core.Consent;

/// <summary>
/// The recipients the user said yes to, in <c>%USERPROFILE%\.freefall\client-consent.json</c>
/// (<c>{"accepted": [...]}</c>): the same file and rule as the command-line
/// client (clients/core/src/consent.rs). A session whose recipients were all
/// accepted goes ahead; a new one asks again. Everything staying on this PC
/// still needs the first yes.
/// </summary>
public sealed class ConsentStore(string path)
{
    sealed class Stored
    {
        public List<string> Accepted { get; set; } = [];
    }

    /// <summary>The accepted recipients; null before the first yes.</summary>
    public IReadOnlySet<string>? Accepted()
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("accepted", out var a) || a.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            return a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The recipients not accepted yet; all of them before the first yes.</summary>
    public IReadOnlyList<string> New(IEnumerable<string> recipients)
    {
        var before = Accepted();
        return [.. recipients.Where(r => before is null || !before.Contains(r))];
    }

    /// <summary>Whether these recipients need the user's yes first.</summary>
    public bool NeedsYes(IReadOnlyCollection<string> recipients) => Accepted() is null || New(recipients).Count > 0;

    /// <summary>Remember a yes for these recipients (added to the earlier ones).</summary>
    public void Accept(IEnumerable<string> recipients)
    {
        var all = new SortedSet<string>(Accepted() ?? new HashSet<string>(), StringComparer.Ordinal);
        foreach (var r in recipients)
        {
            all.Add(r);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var text = JsonSerializer.Serialize(new Dictionary<string, SortedSet<string>> { ["accepted"] = all }, Indented);
        File.WriteAllText(path, text);
    }

    /// <summary>Forget every yes (Settings > Privacy): the next session asks again. The
    /// command-line client reads the same file, so it asks again too.</summary>
    public void Forget()
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>The question the disclosure window asks.</summary>
    public static string Question(IReadOnlyList<string> recipients, IReadOnlyList<string> newOnes, bool firstTime)
    {
        var whom = recipients.Count == 0
            ? "the brain on this PC; it names no hosted service"
            : string.Join(", ", recipients);
        var changed = firstTime || newOnes.Count == 0
            ? ""
            : $" The recipients changed since you last accepted: {string.Join(", ", newOnes)} {(newOnes.Count == 1 ? "is" : "are")} new.";
        return $"Freefall sends your screen, the text you type and the text of the app you use to {whom}, while you use it.{changed} No screen is sent before you accept.";
    }
}
