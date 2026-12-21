using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Freefall.Core.Updates;

/// <summary>MAJOR.MINOR.PATCH, nothing else (no "v", no suffix), as <c>SEMVER</c> in src/freefall/update.py.</summary>
public readonly record struct UpdateVersion(int Major, int Minor, int Patch) : IComparable<UpdateVersion>
{
    public static bool TryParse(string? text, out UpdateVersion version)
    {
        version = default;
        var parts = (text ?? "").Trim().Split('.');
        if (parts.Length != 3)
        {
            return false;
        }
        var n = new int[3];
        for (var i = 0; i < 3; i++)
        {
            var p = parts[i];
            if (p.Length is 0 or > 6 || !p.All(char.IsAsciiDigit) || (p.Length > 1 && p[0] == '0'))
            {
                return false;
            }
            n[i] = int.Parse(p, NumberStyles.None, CultureInfo.InvariantCulture);
        }
        version = new UpdateVersion(n[0], n[1], n[2]);
        return true;
    }

    public int CompareTo(UpdateVersion other) =>
        Major != other.Major ? Major.CompareTo(other.Major) : Minor != other.Minor ? Minor.CompareTo(other.Minor) : Patch.CompareTo(other.Patch);

    public static bool operator <(UpdateVersion a, UpdateVersion b) => a.CompareTo(b) < 0;

    public static bool operator >(UpdateVersion a, UpdateVersion b) => a.CompareTo(b) > 0;

    public static bool operator <=(UpdateVersion a, UpdateVersion b) => a.CompareTo(b) <= 0;

    public static bool operator >=(UpdateVersion a, UpdateVersion b) => a.CompareTo(b) >= 0;

    public override string ToString() => $"{Major}.{Minor}.{Patch}";

    /// <summary>True only for a strictly newer, well-formed version: never a downgrade or a reinstall.</summary>
    public static bool IsNewer(string candidate, string current) =>
        TryParse(candidate, out var c) && TryParse(current, out var cur) && c > cur;
}

/// <summary>The installer for this computer, as the signed manifest names it.</summary>
/// <param name="Publisher">The Authenticode signer the manifest names (<c>publisher</c>); null when it names none.</param>
public sealed record UpdateAsset(string Name, long Size, string Sha256, string? Publisher);

/// <summary>A verified newer release (from <c>check</c>), or a verified file on disk (from
/// <c>download</c>: <see cref="Path"/>).</summary>
public sealed record UpdateInfo(
    string Current,
    string Version,
    string Tag,
    string? Published,
    Uri? NotesUrl,
    Uri? ReleasesUrl,
    string? Platform,
    UpdateAsset Asset,
    string? Path = null);

public enum UpdateStatus
{
    Available,
    Downloaded,
    UpToDate,
    /// <summary>This build ships no update key: nothing can be verified, nothing was asked.</summary>
    NoKey,
    NoBuild,
    Failed,
}

/// <summary>What a check or a download came to. <see cref="Message"/> is for the user;
/// <see cref="ReleasesUrl"/> backs a "View releases" button.</summary>
public sealed record UpdateOutcome(UpdateStatus Status, string Message, UpdateInfo? Info = null, Uri? ReleasesUrl = null)
{
    public bool Available => Status is UpdateStatus.Available or UpdateStatus.Downloaded;

    public static UpdateOutcome Failed(string message, Uri? releases = null) => new(UpdateStatus.Failed, message, null, releases);
}

public enum UpdateTrigger
{
    /// <summary>"Check for updates".</summary>
    User,
    /// <summary>The opt-in daily check (Settings > General, off by default).</summary>
    Daily,
}

public enum UpdateNextKind
{
    AskToDownload,
    AskToInstall,
    /// <summary>Show a quiet note; the daily check never downloads on its own.</summary>
    NotifyOnly,
    TellUser,
    StayQuiet,
}

public sealed record UpdateNext(UpdateNextKind Kind, string? Message = null);

/// <summary>Reads the one JSON object <c>freefall.cli update check|download --json</c> prints
/// (src/freefall/update.py <c>cmd_update</c>, <c>Found.as_json</c>, <c>check</c>, <c>download</c>).</summary>
public static partial class UpdateJsonParser
{
    public const string Unreadable = "Freefall could not read the update check's answer. Try again later.";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex AssetName();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Hex();

    /// <summary>Any surprise is a plain failure, and an offer that is not strictly newer than
    /// <paramref name="current"/>, or for another platform, is refused here too.</summary>
    public static UpdateOutcome Parse(string output, string current, string platform = UpdateService.Platform)
    {
        if (BrainLine(output) is not { } line)
        {
            return UpdateOutcome.Failed(Unreadable);
        }
        RawUpdate? raw;
        try
        {
            raw = JsonSerializer.Deserialize(line, UpdateJson.Default.RawUpdate);
        }
        catch (JsonException)
        {
            return UpdateOutcome.Failed(Unreadable);
        }
        if (raw?.Status is not { } status)
        {
            return UpdateOutcome.Failed(Unreadable);
        }
        var releases = WebUrl(raw.ReleasesUrl);
        switch (status)
        {
            case "up_to_date":
                return new(UpdateStatus.UpToDate, raw.Message ?? "Freefall is up to date.", null, releases);
            case "no_key":
                return new(UpdateStatus.NoKey, raw.Message ?? "This build cannot verify updates.", null, releases);
            case "no_build":
                return new(UpdateStatus.NoBuild, raw.Message ?? "There is no build for this computer.", null, releases);
            case "error":
                return UpdateOutcome.Failed(raw.Error ?? Unreadable, releases);
            case "available" or "downloaded":
                break;
            default:
                return UpdateOutcome.Failed(Unreadable, releases);
        }
        if (raw.Version is not { } v || raw.Tag is not { } tag || tag != "v" + v || raw.Asset is not { } a ||
            a.Name is not { } name || !AssetName().IsMatch(name) || name.Contains("..", StringComparison.Ordinal) ||
            a.Size <= 0 || a.Sha256 is not { } sha || !Sha256Hex().IsMatch(sha) ||
            a.Publisher is { Length: 0 or > 200 } ||
            (raw.Platform is not null && raw.Platform != platform))
        {
            return UpdateOutcome.Failed(Unreadable, releases);
        }
        if (!UpdateVersion.IsNewer(v, current))
        {
            return UpdateOutcome.Failed($"The update would not be newer than {current}, so it was refused.", releases);
        }
        var info = new UpdateInfo(current, v, tag, raw.Published, WebUrl(raw.NotesUrl), releases, raw.Platform,
            new UpdateAsset(name, a.Size, sha, a.Publisher), raw.Path);
        if (status == "available")
        {
            return new(UpdateStatus.Available, $"Freefall {v} is available (you have {current}).", info, releases);
        }
        if (raw.Path is not { } path || !System.IO.Path.IsPathFullyQualified(path))
        {
            return UpdateOutcome.Failed(Unreadable, releases);
        }
        return new(UpdateStatus.Downloaded, $"Freefall {v} is downloaded and verified.", info, releases);
    }

    /// <summary>A download progress line on stderr: <c>{"progress": N, "total": M}</c>.</summary>
    public static (long Done, long Total)? Progress(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{'))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("progress", out var p) && p.TryGetInt64(out var done) &&
                root.TryGetProperty("total", out var t) && t.TryGetInt64(out var total) && total > 0 && done >= 0)
            {
                return (done, total);
            }
        }
        catch (JsonException)
        {
            // Not a progress line.
        }
        return null;
    }

    static string? BrainLine(string output) => Brain.BrainCommand.LastJsonLine(output ?? "");

    /// <summary>A page to open in the browser: http or https only, never another scheme.</summary>
    static Uri? WebUrl(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) ? u : null;
}

internal sealed class RawUpdate
{
    public string? Status { get; set; }
    public string? Current { get; set; }
    public string? Version { get; set; }
    public string? Tag { get; set; }
    public string? Published { get; set; }
    public string? NotesUrl { get; set; }
    public string? ReleasesUrl { get; set; }
    public string? Platform { get; set; }
    public RawAsset? Asset { get; set; }
    public string? Path { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
}

internal sealed class RawAsset
{
    public string? Name { get; set; }
    public long Size { get; set; }
    public string? Sha256 { get; set; }
    public string? TeamId { get; set; }
    public string? Publisher { get; set; }
}

/// <summary>When the daily check last ran, and a version the user chose to skip
/// (<c>%LOCALAPPDATA%\Freefall\update-state.json</c>).</summary>
public sealed class UpdateState
{
    public DateTimeOffset? LastCheck { get; set; }
    public string? SkippedVersion { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RawUpdate))]
internal sealed partial class UpdateJson : JsonSerializerContext;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UpdateState))]
internal sealed partial class UpdateStateJson : JsonSerializerContext;

/// <summary>Loads and saves <see cref="UpdateState"/>; a damaged file is a fresh state.</summary>
public sealed class UpdateStateStore
{
    readonly string _path;
    readonly object _gate = new();

    public UpdateStateStore(string? path = null)
    {
        _path = path ?? System.IO.Path.Combine(Settings.AppPaths.LocalData, "update-state.json");
        Current = Load();
    }

    public UpdateState Current { get; private set; }

    UpdateState Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                return JsonSerializer.Deserialize(File.ReadAllText(_path), UpdateStateJson.Default.UpdateState) ?? new UpdateState();
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // A damaged file only means the next daily check runs early.
        }
        return new UpdateState();
    }

    /// <summary>Change the state and save it. A file that cannot be written keeps the change in memory.</summary>
    public void Update(Action<UpdateState> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            var next = new UpdateState { LastCheck = Current.LastCheck, SkippedVersion = Current.SkippedVersion };
            change(next);
            Current = next;
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(next, UpdateStateJson.Default.UpdateState));
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Not worth failing an update check over.
            }
        }
    }
}
