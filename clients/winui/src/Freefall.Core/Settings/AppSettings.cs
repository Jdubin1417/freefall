using System.Text.Json;
using System.Text.Json.Serialization;

namespace Freefall.Core.Settings;

/// <summary>
/// Everything the user sets (the Mac app's UserDefaults keys), kept in
/// <c>%LOCALAPPDATA%\Freefall\settings.json</c>. API keys are never here:
/// they live in Windows Credential Manager.
/// </summary>
public sealed class AppSettings
{
    // General
    /// <summary>dry-run, background, guide or drive. Dry-run until the user picks.</summary>
    public string Mode { get; set; } = "dry-run";
    public bool ShowBuddy { get; set; } = true;
    /// <summary>Keep the companion on screen when Freefall is idle. Off: it shows only while
    /// Freefall works, listens or asks, and leaves a moment after.</summary>
    public bool CompanionWhenIdle { get; set; }
    public bool FollowCursor { get; set; } = true;
    /// <summary>slow, normal or fast: how fast the companion flies.</summary>
    public string CursorSpeed { get; set; } = "normal";
    public bool DrawingOn { get; set; } = true;
    /// <summary>The model sees its own drawings in full-screen frames (draw.visible).</summary>
    public bool DrawingsVisible { get; set; } = true;
    public bool StartAtLogin { get; set; }
    public bool DailyUpdateCheck { get; set; }

    // Safety
    public bool ConfirmRisky { get; set; } = true;
    /// <summary>Seconds a confirmation waits before it is a no (1-10).</summary>
    public int Countdown { get; set; } = 3;
    /// <summary>Allow Drive mode: real mouse and keyboard.</summary>
    public bool DriveConsent { get; set; }
    /// <summary>local, or a hosted safety-check spec.</summary>
    public string Decider { get; set; } = "local";

    // Models
    public string Provider { get; set; } = "openrouter";
    public string Model { get; set; } = "";
    /// <summary>Self-hosted and custom endpoints: vendor -> base URL.</summary>
    public Dictionary<string, string> BaseUrls { get; set; } = [];
    /// <summary>Let the brain use plain http:// to another computer (a server on the LAN or
    /// Tailscale). Off: http only to this PC (FREEFALL_ALLOW_CLEARTEXT_BASE_URL).</summary>
    public bool AllowCleartextHttp { get; set; }

    // Brain
    public string BrainUrl { get; set; } = "ws://127.0.0.1:8765/v1/session";
    public bool AutoStartBrain { get; set; } = true;
    /// <summary>A Python with the brain installed; empty: found automatically.</summary>
    public string BrainPython { get; set; } = "";

    // Privacy
    /// <summary>screen (full screen) or app (Private mode).</summary>
    public string CaptureMode { get; set; } = "screen";
    public string PrivateApp { get; set; } = "";
    /// <summary>Let Freefall's own windows into the frames (off: excluded from capture).</summary>
    public bool SeeFreefall { get; set; }
    public bool MemoryOn { get; set; }

    // Voice
    public string Stt { get; set; } = "off";
    public string SttLanguage { get; set; } = "";
    public string LiveProvider { get; set; } = "gemini-live:gemini-live-1";
    public bool LiveSpeak { get; set; } = true;
    /// <summary>Speech stays on this PC: Live is refused and hosted speech-to-text is not used.</summary>
    public bool VoiceLocal { get; set; }
    public string MicDevice { get; set; } = "";
    public bool SpeakReplies { get; set; }
    public string VoiceName { get; set; } = "";
    /// <summary>0 slow, 0.5 normal, 1 fast.</summary>
    public double VoiceRate { get; set; } = 0.5;

    // Shortcuts
    public string TalkShortcut { get; set; } = "Ctrl+Space";
    public string OpenShortcut { get; set; } = "Ctrl+Alt+Space";
    public string StopShortcut { get; set; } = "";

    // First run
    public bool Onboarded { get; set; }
    public string OnboardingStep { get; set; } = "";
    public List<string> DisclosedRecipients { get; set; } = [];

    /// <summary>The model spec the brain gets as --app-provider.</summary>
    [JsonIgnore]
    public string ProviderSpec
    {
        get
        {
            var p = Providers.ProviderCatalog.ByVendor(Provider);
            var model = string.IsNullOrWhiteSpace(Model) ? p.DefaultModel : Model.Trim();
            return $"{p.Vendor}:{model}";
        }
    }

    /// <summary>The mode a session may start in, as the Mac app's <c>effectiveMode</c>.</summary>
    [JsonIgnore]
    public string EffectiveMode
    {
        get
        {
            if (Providers.ProviderCatalog.ByVendor(Provider).Scripted)
            {
                return Mode == "guide" ? "guide" : "dry-run";
            }
            if (Mode == "drive" && !DriveConsent)
            {
                return "dry-run";
            }
            // Windows acts in the background only on one bound app.
            if (Mode == "background" && (CaptureMode != "app" || string.IsNullOrWhiteSpace(PrivateApp)))
            {
                return "dry-run";
            }
            return Mode;
        }
    }

    [JsonIgnore]
    public int CountdownClamped => Math.Clamp(Countdown, 1, 10);

    public AppSettings Clone() =>
        JsonSerializer.Deserialize(JsonSerializer.Serialize(this, AppJson.Default.AppSettings), AppJson.Default.AppSettings)!;
}

/// <summary>Loads and saves <see cref="AppSettings"/>; a broken file falls back to defaults.</summary>
public sealed class SettingsStore
{
    readonly string _path;
    readonly object _gate = new();

    public SettingsStore(string? path = null)
    {
        _path = path ?? Path.Combine(AppPaths.LocalData, "settings.json");
        Current = Load();
    }

    public AppSettings Current { get; private set; }

    public event Action<AppSettings>? Changed;

    AppSettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                return JsonSerializer.Deserialize(File.ReadAllText(_path), AppJson.Default.AppSettings) ?? new AppSettings();
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // A damaged file is not worth failing to start over.
        }
        return new AppSettings();
    }

    /// <summary>Change settings, save them and tell listeners.</summary>
    public void Update(Action<AppSettings> change)
    {
        AppSettings next;
        lock (_gate)
        {
            next = Current.Clone();
            change(next);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(next, AppJson.Default.AppSettings));
            File.Move(tmp, _path, overwrite: true);
            Current = next;
        }
        Changed?.Invoke(next);
    }
}
