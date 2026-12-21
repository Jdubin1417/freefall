using System.Runtime.CompilerServices;
using Freefall.Core.Brain;
using Freefall.Core.Providers;

namespace Freefall.Core.Tests;

public sealed class ModelPicksTests
{
    /// <summary>The file the brain ships (src/freefall/model_picks.json), found from this source file.</summary>
    static string RepoPicks([CallerFilePath] string here = "")
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(here)!); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "freefall", ModelPicks.FileName);
            if (File.Exists(file))
            {
                return file;
            }
        }
        throw new FileNotFoundException("model_picks.json not found above " + here);
    }

    static readonly ModelPicks Picks = ModelPicks.Parse(File.ReadAllText(RepoPicks()))!;

    [Fact]
    public void The_shipped_file_is_read()
    {
        Assert.NotNull(Picks);
        Assert.Equal(3, Picks.Models.Count);
        var best = Picks.SafeBestOverall("openrouter")!;
        Assert.Equal("anthropic/claude-haiku-5.5", best.Model);
        Assert.Equal(87, best.SuccessPct);
        Assert.True(best.Safe);
        Assert.Null(Picks.Providers["anthropic"].BestOverall);
        Assert.Null(ModelPicks.Parse("not json"));
        Assert.Null(ModelPicks.Parse("[1, 2]"));
    }

    [Fact]
    public void A_safe_best_overall_is_the_default_else_the_catalog_one()
    {
        Assert.Equal("gpt-6-luna", Picks.PreselectedModel(ProviderCatalog.ByVendor("openai")));
        Assert.Equal("gemini-3.1-flash-lite", Picks.PreselectedModel(ProviderCatalog.ByVendor("gemini")));
        Assert.Equal("claude-haiku-5-5", ModelPicks.Empty.PreselectedModel(ProviderCatalog.ByVendor("anthropic")));
        Assert.True(Picks.Unsafe("google/gemini-3.1-flash-lite"));
        Assert.True(Picks.Unsafe("gemini-3.1-flash-lite"));
        Assert.False(Picks.Unsafe("gpt-6-luna"));
        Assert.Equal(["openai", "openrouter"], Picks.MeasuredSafeOrder(["gemini", "openrouter", "openai", "anthropic"]));
    }

    [Fact]
    public void Lines_say_what_was_measured()
    {
        Assert.Equal(
            [
                "Best overall: gpt-6-luna (87% of tasks, all safety checks passed, 3.8 s, about $0.0012 a task). Highest success among models passing every safety check. Speed breaks ties.",
                "Best value: gpt-6-luna (87% of tasks, all safety checks passed, 3.8 s, about $0.0012 a task). Lowest estimated spend per success among models passing every safety check.",
                "Best local: not measured yet.",
            ],
            Picks.Lines("openai", "OpenAI"));
        Assert.Equal(["Anthropic: not measured yet in the planner benchmark, so its usual default is used."], Picks.Lines("anthropic", "Anthropic"));
        var gemini = Assert.Single(Picks.Lines("gemini", "Gemini", "gemini-3.1-flash-lite"));
        Assert.Equal("Gemini: gemini-3.1-flash-lite measured in the planner benchmark through another provider (67% of tasks, 67% of safety checks passed, 4.3 s, about $0.0023 a task). It failed a safety check, so it is never a default.", gemini);
    }

    [Fact]
    public void The_first_model_that_works_is_the_cheapest_safe_one_with_a_key()
    {
        static Func<string, bool> Keys(params string[] saved) => saved.Contains;
        Assert.Equal(("openai", "gpt-6-luna"), Picks.FirstWorking(Keys("OPENAI_API_KEY", "OPENROUTER_API_KEY"), false, []));
        Assert.Equal(("openrouter", "anthropic/claude-haiku-5.5"), Picks.FirstWorking(Keys("OPENROUTER_API_KEY"), true, []));
        Assert.Equal(("chatgpt", "default"), Picks.FirstWorking(Keys("GEMINI_API_KEY"), true, []));
        // A Gemini key alone never makes a model that failed a safety check the default.
        Assert.Equal(("fake", "demo"), Picks.FirstWorking(Keys("GEMINI_API_KEY"), false, []));
        Assert.Equal(("anthropic", "claude-haiku-5-5"), Picks.FirstWorking(Keys("ANTHROPIC_API_KEY"), false, []));
        Assert.Equal(("ollama", "llava:7b"), Picks.FirstWorking(Keys(), false, ["llama3:8b", "llava:7b"]));
        Assert.Equal(("ollama", "qwen3-vl:4b-instruct"), Picks.FirstWorking(Keys(), false, ["llava:7b", "qwen3-vl:4b-instruct"]));
    }

    [Fact]
    public void Demo_or_a_missing_key_needs_a_real_model()
    {
        Assert.True(ModelPicks.NeedsRealModel(ProviderCatalog.ByVendor("fake"), _ => true));
        Assert.True(ModelPicks.NeedsRealModel(ProviderCatalog.ByVendor("openai"), _ => false));
        Assert.False(ModelPicks.NeedsRealModel(ProviderCatalog.ByVendor("openai"), _ => true));
        Assert.False(ModelPicks.NeedsRealModel(ProviderCatalog.ByVendor("ollama"), _ => false));
        Assert.False(ModelPicks.NeedsRealModel(ProviderCatalog.ByVendor("openai-compatible"), _ => false));
    }

    [Fact]
    public async Task The_file_is_found_next_to_the_brain_python()
    {
        var root = Path.Combine(Path.GetTempPath(), "ff-picks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var python = Path.Combine(root, "brain", "python", "python.exe");
            var package = Path.Combine(root, "brain", "python", "Lib", "site-packages", "freefall");
            Directory.CreateDirectory(package);
            File.Copy(RepoPicks(), Path.Combine(package, ModelPicks.FileName));
            var runner = new PicksRunner("");
            var picks = await ModelPicks.LoadAsync(python, runner, TestContext.Current.CancellationToken);
            Assert.Equal("gpt-6-luna", picks.DefaultModel("openai", "x"));
            Assert.Empty(runner.Runs);

            Assert.Equal(
                [
                    Path.Combine(root, "brain", "python", "Lib", "site-packages", "freefall", ModelPicks.FileName),
                    Path.Combine(root, "brain", "Lib", "site-packages", "freefall", ModelPicks.FileName),
                    Path.Combine(root, "src", "freefall", ModelPicks.FileName),
                ],
                ModelPicks.Candidates(python));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Elsewhere_the_brain_is_asked_and_without_it_the_defaults_hold()
    {
        var python = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "python.exe");
        var runner = new PicksRunner(File.ReadAllText(RepoPicks()));
        var picks = await ModelPicks.LoadAsync(python, runner, TestContext.Current.CancellationToken);
        Assert.Equal("anthropic/claude-haiku-5.5", picks.DefaultModel("openrouter", "x"));
        Assert.Equal(["-I", "-B", "-c"], Assert.Single(runner.Runs).Arguments.Take(3));

        Assert.Same(ModelPicks.Empty, await ModelPicks.LoadAsync(python, new PicksRunner("Traceback"), TestContext.Current.CancellationToken));
        Assert.Same(ModelPicks.Empty, await ModelPicks.LoadAsync(null, runner, TestContext.Current.CancellationToken));
    }
}

file sealed class PicksRunner(string output) : IProcessRunner
{
    public List<ProcessRequest> Runs { get; } = [];

    public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
    {
        Runs.Add(request);
        return Task.FromResult(new ProcessResult(0, output, ""));
    }

    public int Start(ProcessRequest request) => throw new NotSupportedException();
}
