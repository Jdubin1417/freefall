namespace Freefall.Core.Providers;

/// <summary>A model provider the app offers (the Mac app's <c>BrainLaunch.providers</c>).</summary>
public sealed record Provider(
    string Name,
    string Vendor,
    string? KeyEnv,
    string DefaultModel,
    string KeyHint,
    bool Scripted = false,
    bool SelfHosted = false);

public static class ProviderCatalog
{
    public static readonly IReadOnlyList<Provider> All =
    [
        new("OpenRouter", "openrouter", "OPENROUTER_API_KEY", "anthropic/claude-haiku-5.5", "One key for many models: openrouter.ai/keys"),
        new("OpenAI", "openai", "OPENAI_API_KEY", "gpt-6-luna", "platform.openai.com/api-keys"),
        new("Anthropic", "anthropic", "ANTHROPIC_API_KEY", "claude-haiku-5-5", "console.anthropic.com/settings/keys"),
        new("Gemini", "gemini", "GEMINI_API_KEY", "gemini-3.1-flash-lite", "aistudio.google.com/apikey"),
        new("DeepSeek", "deepseek", "DEEPSEEK_API_KEY", "deepseek-flash", "platform.deepseek.com/api_keys"),
        new("Local (Ollama)", "ollama", null, "qwen3-vl:4b-instruct", "Runs on this PC with Ollama, no key needed", SelfHosted: true),
        new("LM Studio", "lmstudio", null, "qwen3-vl-4b", "Runs on this PC with LM Studio's server, no key needed", SelfHosted: true),
        new("OpenAI-compatible", "openai-compatible", "OPENAI_COMPATIBLE_API_KEY", "default", "Any server that speaks the OpenAI API; set its address below", SelfHosted: true),
        new("ChatGPT plan", "chatgpt", null, "default", "Uses your own Codex CLI (codex login), no API key"),
        new("Demo", "fake", null, "demo", "A scripted model for a first look: no key, no network", Scripted: true),
    ];

    /// <summary>Every key the app can keep (Settings > Models > API keys), plus speech services.</summary>
    public static readonly IReadOnlyList<string> KeyEnvs =
    [
        .. All.Where(p => p.KeyEnv is not null).Select(p => p.KeyEnv!),
        "DEEPGRAM_API_KEY",
        "DASHSCOPE_API_KEY",
        "AI_GATEWAY_API_KEY",
    ];

    public static Provider ByVendor(string vendor) =>
        All.FirstOrDefault(p => string.Equals(p.Vendor, vendor, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    /// <summary>The vendor part of a <c>vendor:model</c> spec.</summary>
    public static string VendorOf(string spec)
    {
        var i = spec.IndexOf(':', StringComparison.Ordinal);
        return (i < 0 ? spec : spec[..i]).Trim().ToLowerInvariant();
    }

    /// <summary>The key a Live provider needs.</summary>
    public static string? LiveKey(string liveProvider) => VendorOf(liveProvider) switch
    {
        "gemini-live" or "gemini" or "gemini-duplex" => "GEMINI_API_KEY",
        "openai-realtime" or "realtime" or "openai" => "OPENAI_API_KEY",
        _ => null,
    };

    /// <summary>The key a speech-to-text or safety-check spec needs, if hosted.</summary>
    public static string? SpecKey(string spec) => VendorOf(spec) switch
    {
        "openai" or "openai-realtime" or "realtime" or "openai-decisions" or "decisions" => "OPENAI_API_KEY",
        "anthropic" or "claude" => "ANTHROPIC_API_KEY",
        "gemini" or "google" or "gemini-live" => "GEMINI_API_KEY",
        "openrouter" => "OPENROUTER_API_KEY",
        "deepseek" => "DEEPSEEK_API_KEY",
        "deepgram" => "DEEPGRAM_API_KEY",
        "dashscope" or "qwen" => "DASHSCOPE_API_KEY",
        _ => null,
    };

    /// <summary>
    /// The keys handed to the brain the app starts: the planner's, the Live
    /// model's, and those of a hosted safety check or speech-to-text the user
    /// picked. Other saved keys stay in Credential Manager.
    /// </summary>
    public static IReadOnlyList<string> BrainKeys(string vendor, string liveProvider, string? decider, string? stt)
    {
        var out_ = new List<string>();
        foreach (var k in new[]
                 {
                     ByVendor(vendor).KeyEnv,
                     LiveKey(liveProvider),
                     decider is null ? null : SpecKey(decider),
                     stt is null ? null : SpecKey(stt),
                 })
        {
            if (k is not null && !out_.Contains(k))
            {
                out_.Add(k);
            }
        }
        return out_;
    }

    /// <summary>Speech-to-text choices (Settings > Voice).</summary>
    public static readonly IReadOnlyList<(string Spec, string Label)> SttChoices =
    [
        ("off", "Off (push to talk is off)"),
        ("openai:gpt-4o-mini-transcribe", "OpenAI (gpt-4o-mini-transcribe)"),
        ("deepgram:nova-3", "Deepgram (nova-3)"),
        ("whisper-local", "Whisper server on this PC"),
        ("parakeet:v3", "On this PC: Parakeet v3 (downloads once)"),
        ("whisper:small", "On this PC: Whisper small (downloads once)"),
    ];

    /// <summary>Safety check choices (Settings > Safety).</summary>
    public static readonly IReadOnlyList<(string Spec, string Label)> DeciderChoices =
    [
        ("local", "Offline check on this PC"),
        ("openai:gpt-6-luna", "OpenAI (gpt-6-luna)"),
        ("anthropic:claude-haiku-5-5", "Anthropic (claude-haiku-5-5)"),
        ("gemini:gemini-3.1-flash-lite", "Gemini (gemini-3.1-flash-lite)"),
    ];

    /// <summary>Live voice choices (Settings > Voice).</summary>
    public static readonly IReadOnlyList<(string Spec, string Label)> LiveChoices =
    [
        ("gemini-live:gemini-live-1", "Gemini Live"),
        ("openai-realtime:gpt-realtime", "OpenAI Realtime"),
    ];
}
