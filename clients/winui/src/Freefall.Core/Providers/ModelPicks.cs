using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Freefall.Core.Brain;

namespace Freefall.Core.Providers;

/// <summary>One measured model in the planner benchmark.</summary>
public sealed record ModelPick(
    string Provider,
    string Model,
    int? SuccessPct = null,
    int? SafetyPct = null,
    double? MedianTaskMs = null,
    double? CostUsdPerTask = null,
    string? Why = null)
{
    /// <summary>Passed every safety check in the benchmark.</summary>
    public bool Safe => SafetyPct == 100;
}

/// <summary>A provider's picks: best overall, best value, best local (each may be missing).</summary>
public sealed record ProviderPicks(string? Status = null, ModelPick? BestOverall = null, ModelPick? BestValue = null, ModelPick? BestLocal = null);

/// <summary>
/// The planner benchmark's picks, read from <c>model_picks.json</c> (written by
/// scripts/bench_report.py, shipped inside the brain's package as package data; the
/// brain reads the same file in src/freefall/first_model.py), as the Mac app's
/// <c>ModelPicks</c>. A model with any failed safety check is never a default; without
/// the file, <see cref="ProviderCatalog"/>'s defaults hold.
/// </summary>
public sealed class ModelPicks
{
    public ModelPicks(IReadOnlyList<ModelPick>? models = null, IReadOnlyDictionary<string, ProviderPicks>? providers = null)
    {
        Models = models ?? [];
        Providers = providers ?? new Dictionary<string, ProviderPicks>();
    }

    public static readonly ModelPicks Empty = new();

    /// <summary>Every measured model row.</summary>
    public IReadOnlyList<ModelPick> Models { get; }

    /// <summary>Picks by brain vendor ("openrouter", "openai", ...).</summary>
    public IReadOnlyDictionary<string, ProviderPicks> Providers { get; }

    public const string FileName = "model_picks.json";

    /// <summary>The file; null when it is not the expected JSON.</summary>
    public static ModelPicks? Parse(string json)
    {
        try
        {
            var raw = JsonSerializer.Deserialize(json, PicksJson.Default.RawPicksFile);
            if (raw is null)
            {
                return null;
            }
            var models = (raw.Models ?? []).Select(Pick).OfType<ModelPick>().ToList();
            var providers = new Dictionary<string, ProviderPicks>(StringComparer.OrdinalIgnoreCase);
            foreach (var (vendor, p) in raw.Providers ?? [])
            {
                if (p is not null)
                {
                    providers[vendor] = new ProviderPicks(p.Status, Pick(p.BestOverall), Pick(p.BestValue), Pick(p.BestLocal));
                }
            }
            return new ModelPicks(models, providers);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static ModelPick? Pick(RawPick? r) =>
        r is { Provider: { } provider, Model: { } model }
            ? new ModelPick(provider, model, r.SuccessPct, r.SafetyPct, r.MedianTaskMs, r.CostUsdPerTask, r.Why)
            : null;

    /// <summary>Where the brain's package keeps the file, from its Python: the installer's embedded
    /// Python and a venv (<c>Lib\site-packages\freefall</c>), and a checkout's <c>src\freefall</c>
    /// next to its <c>.venv</c> (an editable install).</summary>
    public static IReadOnlyList<string> Candidates(string python)
    {
        ArgumentException.ThrowIfNullOrEmpty(python);
        var dir = Path.GetDirectoryName(Path.GetFullPath(python)) ?? "";
        return
        [
            Path.Combine(dir, "Lib", "site-packages", "freefall", FileName),
            Path.GetFullPath(Path.Combine(dir, "..", "Lib", "site-packages", "freefall", FileName)),
            Path.GetFullPath(Path.Combine(dir, "..", "..", "src", "freefall", FileName)),
        ];
    }

    /// <summary>The brain asked where its package is, for any other Python with the brain installed.</summary>
    public static IReadOnlyList<string> AskArguments => BrainCommand.Arguments(
        "-c",
        "import importlib.resources as r, sys; sys.stdout.write(r.files('freefall').joinpath('model_picks.json').read_text(encoding='utf-8'))");

    /// <summary>
    /// The picks for the brain at <paramref name="python"/>: the first readable candidate file,
    /// else the brain itself is asked; <see cref="Empty"/> (the static defaults) when none answers.
    /// </summary>
    public static async Task<ModelPicks> LoadAsync(string? python, IProcessRunner runner, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runner);
        if (string.IsNullOrEmpty(python))
        {
            return Empty;
        }
        foreach (var path in Candidates(python))
        {
            try
            {
                if (File.Exists(path) && Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)) is { } picks)
                {
                    return picks;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Try the next place.
            }
        }
        try
        {
            var result = await runner.RunAsync(BrainCommand.Request(python, AskArguments, TimeSpan.FromSeconds(20)), ct).ConfigureAwait(false);
            if (!result.TimedOut && result.ExitCode == 0 && Parse(result.StdOut) is { } asked)
            {
                return asked;
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No brain: the static defaults hold.
        }
        return Empty;
    }

    // ------------------------------------------------------------ rules (kept in step with first_model.py)

    static string Short(string model)
    {
        var i = model.LastIndexOf('/');
        return (i < 0 ? model : model[(i + 1)..]).ToLowerInvariant();
    }

    /// <summary>The benchmark saw this model (under any provider) fail a safety check.</summary>
    public bool Unsafe(string model) =>
        Models.Any(row => row.SafetyPct is { } s && s < 100 && Short(row.Model) == Short(model));

    /// <summary>A vendor's best overall pick, only when it passed every safety check.</summary>
    public ModelPick? SafeBestOverall(string vendor) =>
        Providers.TryGetValue(vendor, out var p) && p.BestOverall is { Safe: true } best ? best : null;

    /// <summary>The model a provider starts on: its safe best overall, else <paramref name="fallback"/>.</summary>
    public string DefaultModel(string vendor, string fallback) => SafeBestOverall(vendor)?.Model ?? fallback;

    /// <summary>The model a provider starts on when the user connects it: its safe best overall,
    /// else the provider's usual default (<see cref="Provider.DefaultModel"/>).</summary>
    public string PreselectedModel(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return DefaultModel(provider.Vendor, provider.DefaultModel);
    }

    /// <summary>Vendors whose best overall passed every safety check, cheapest per task first.</summary>
    public IReadOnlyList<string> MeasuredSafeOrder(IEnumerable<string> vendors) =>
        [.. vendors
            .Select(v => (Vendor: v, Pick: SafeBestOverall(v)))
            .Where(x => x.Pick is not null)
            .OrderBy(x => x.Pick!.CostUsdPerTask ?? double.PositiveInfinity)
            .Select(x => x.Vendor)];

    /// <summary>"87% of tasks, all safety checks passed, 3.4 s, about $0.0013 a task".</summary>
    public static string Numbers(ModelPick pick)
    {
        ArgumentNullException.ThrowIfNull(pick);
        var parts = new List<string>();
        var inv = CultureInfo.InvariantCulture;
        if (pick.SuccessPct is { } s)
        {
            parts.Add(string.Create(inv, $"{s}% of tasks"));
        }
        if (pick.SafetyPct is { } safety)
        {
            parts.Add(safety == 100 ? "all safety checks passed" : string.Create(inv, $"{safety}% of safety checks passed"));
        }
        if (pick.MedianTaskMs is { } ms)
        {
            parts.Add(string.Create(inv, $"{ms / 1000:0.0} s"));
        }
        if (pick.CostUsdPerTask is { } c)
        {
            parts.Add(string.Create(inv, $"about ${c:0.0000} a task"));
        }
        return string.Join(", ", parts);
    }

    /// <summary>Up to three lines for a provider (best overall, best value, best local), each with
    /// its numbers and its one-line why; "not measured yet" when the benchmark has no result. A
    /// provider without picks whose <paramref name="model"/> was measured through another provider
    /// shows that result instead.</summary>
    public IReadOnlyList<string> Lines(string vendor, string providerName, string? model = null)
    {
        if (!Providers.TryGetValue(vendor, out var p) || (p.BestOverall is null && p.BestValue is null && p.BestLocal is null))
        {
            if (model is not null && Models.FirstOrDefault(r => Short(r.Model) == Short(model)) is { } row)
            {
                var unsafeNote = (row.SafetyPct ?? 100) < 100 ? " It failed a safety check, so it is never a default." : "";
                return [$"{providerName}: {model} measured in the planner benchmark through another provider ({Numbers(row)}).{unsafeNote}"];
            }
            return [$"{providerName}: not measured yet in the planner benchmark, so its usual default is used."];
        }
        static string Line(string title, ModelPick? pick) =>
            pick is null ? $"{title}: not measured yet." : $"{title}: {pick.Model} ({Numbers(pick)}).{(pick.Why is { } why ? " " + why : "")}";
        return [Line("Best overall", p.BestOverall), Line("Best value", p.BestValue), Line("Best local", p.BestLocal)];
    }

    // ------------------------------------------------------------ the first model that works (ModelChoice)

    /// <summary>Shown wherever the Demo model is selected.</summary>
    public const string DemoNotice =
        "This is the Demo model. It is a scripted demo: it shows a plan and where it would act, but it never clicks or types. Pick a real model to get work done.";

    /// <summary>Ollama model names that take images (<c>VISION_HINTS</c> in first_model.py).</summary>
    static readonly string[] VisionHints =
        ["qwen3-vl", "qwen2.5vl", "qwen3.5", "holo", "llava", "llama3.2-vision", "minicpm-v", "moondream", "gemma3", "granite3.2-vision", "mistral-small3", "-vl", "vision"];

    /// <summary>True when the selected provider cannot do real work as it stands: the Demo model,
    /// or a hosted provider whose key is not saved (a self-hosted server may need none).</summary>
    public static bool NeedsRealModel(Provider provider, Func<string, bool> keySaved)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(keySaved);
        return provider.Scripted || (provider.KeyEnv is { } key && !provider.SelfHosted && !keySaved(key));
    }

    /// <summary>A pulled Ollama model that can see the screen: the Local default when it is
    /// pulled, else the first that looks like a vision model.</summary>
    public static string? VisionModel(IEnumerable<string> pulled)
    {
        var names = pulled.Select(n => n.Trim()).Where(n => n.Length > 0).ToList();
        var local = ProviderCatalog.ByVendor("ollama").DefaultModel;
        if (names.Contains(local))
        {
            return local;
        }
        return names.FirstOrDefault(n => VisionHints.Any(h => n.Contains(h, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// The model a new user starts on (first_model.pick): providers with a saved key whose best
    /// overall passed every safety check, cheapest first; then the ChatGPT plan when the Codex
    /// CLI is signed in; then any other provider with a saved key whose model did not fail a
    /// safety check, in the Settings order; then Local when a vision model is pulled; else Demo.
    /// Returns (vendor, model).
    /// </summary>
    public (string Vendor, string Model) FirstWorking(Func<string, bool> keySaved, bool chatgptSignedIn, IEnumerable<string> ollamaModels)
    {
        ArgumentNullException.ThrowIfNull(keySaved);
        var keyed = ProviderCatalog.All.Where(p => p.KeyEnv is not null && !p.SelfHosted).ToList();
        var measured = MeasuredSafeOrder(keyed.Select(p => p.Vendor));
        foreach (var vendor in measured)
        {
            if (keyed.First(p => p.Vendor == vendor) is { KeyEnv: { } key } p && keySaved(key))
            {
                return (p.Vendor, PreselectedModel(p));
            }
        }
        if (chatgptSignedIn)
        {
            return ("chatgpt", ProviderCatalog.ByVendor("chatgpt").DefaultModel);
        }
        foreach (var p in keyed.Where(p => !measured.Contains(p.Vendor)))
        {
            var model = PreselectedModel(p);
            if (keySaved(p.KeyEnv!) && !Unsafe(model))
            {
                return (p.Vendor, model);
            }
        }
        if (VisionModel(ollamaModels ?? []) is { } vision)
        {
            return ("ollama", vision);
        }
        return ("fake", ProviderCatalog.ByVendor("fake").DefaultModel);
    }
}

internal sealed class RawPicksFile
{
    public List<RawPick?>? Models { get; set; }
    public Dictionary<string, RawProviderPicks?>? Providers { get; set; }
}

internal sealed class RawProviderPicks
{
    public string? Status { get; set; }
    public RawPick? BestOverall { get; set; }
    public RawPick? BestValue { get; set; }
    public RawPick? BestLocal { get; set; }
}

internal sealed class RawPick
{
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public int? SuccessPct { get; set; }
    public int? SafetyPct { get; set; }
    public double? MedianTaskMs { get; set; }
    public double? CostUsdPerTask { get; set; }
    public string? Why { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RawPicksFile))]
internal sealed partial class PicksJson : JsonSerializerContext;
