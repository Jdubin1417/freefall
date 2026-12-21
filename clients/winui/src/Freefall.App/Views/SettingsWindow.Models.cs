using Freefall.Core.Brain;
using Freefall.Core.Providers;
using Freefall.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Freefall.App.Views;

/// <summary>Settings > Models: the provider, its model and base URL, and the API keys the
/// brain needs for the picked model, Live, the safety check and speech to text.</summary>
public sealed partial class SettingsWindow
{
    readonly KeyChecker _checker = new();
    ServerModelPicker? _serverModels;
    readonly StackPanel _keysPanel = new() { Spacing = 4 };
    readonly StackPanel _picksPanel = new() { Spacing = 2 };
    /// <summary>The last check's words per key, shown on its card after it is rebuilt.</summary>
    readonly Dictionary<string, string> _keyNotes = [];
    ModelPicks _picks = ModelPicks.Empty;
    string _keysShown = "";

    void BuildModels()
    {
        var p = ModelsPage;
        p.Children.Add(Section("Model"));
        var provider = new ComboBox { MinWidth = 220 };
        Ui.Fill(provider, ProviderCatalog.All.Select(x => (x.Vendor, x.Name)));
        var providerHint = Ui.Hint("");
        var demo = new InfoBar { Severity = InfoBarSeverity.Informational, IsClosable = false, Message = ModelPicks.DemoNotice };
        _loaders.Add(s =>
        {
            var chosen = ProviderCatalog.ByVendor(s.Provider);
            Ui.Select(provider, chosen.Vendor);
            providerHint.Text = chosen.KeyHint;
            Ui.Open(demo, chosen.Scripted);
        });
        provider.SelectionChanged += (_, _) =>
        {
            if (_loading || Ui.Selected(provider) is not { } vendor || vendor == ProviderCatalog.ByVendor(_host.Settings.Current.Provider).Vendor)
            {
                return;
            }
            var chosen = ProviderCatalog.ByVendor(vendor);
            var model = _picks.PreselectedModel(chosen);
            Save(s =>
            {
                s.Provider = chosen.Vendor;
                s.Model = model == chosen.DefaultModel ? "" : model;
            });
        };
        p.Children.Add(Card("Provider", providerHint, provider, demo));

        var modelBox = new AutoSuggestBox { Width = 260, FontFamily = Mono };
        AutomationProperties.SetName(modelBox, "Model");
        var modelHint = Ui.Hint("");
        var serverModels = _serverModels = new ServerModelPicker(_host);
        Border? modelCard = null;
        _loaders.Add(s =>
        {
            var chosen = ProviderCatalog.ByVendor(s.Provider);
            if (modelBox.FocusState == FocusState.Unfocused && modelBox.Text != s.Model)
            {
                modelBox.Text = s.Model;
            }
            modelBox.PlaceholderText = chosen.DefaultModel;
            modelHint.Text = ServerModels.Lists(chosen)
                ? $"Pick one your server lists below, or type its name. Empty: {chosen.DefaultModel}."
                : $"Empty: {chosen.DefaultModel}, the usual model for {chosen.Name}.";
            modelCard!.Visibility = chosen.Scripted ? Visibility.Collapsed : Visibility.Visible;
            RefreshPicks(s);
        });
        modelBox.TextChanged += (sender, a) =>
        {
            if (a.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            {
                sender.ItemsSource = Suggestions(sender.Text);
            }
        };
        modelBox.GotFocus += (_, _) => modelBox.ItemsSource = Suggestions("");
        modelBox.QuerySubmitted += (_, a) => CommitModel(a.ChosenSuggestion as string ?? modelBox.Text);
        modelBox.LostFocus += (_, _) => CommitModel(modelBox.Text);
        modelCard = Card("Model", modelHint, modelBox, serverModels.Root, _picksPanel);
        p.Children.Add(modelCard);

        var baseUrl = Text(BaseUrl, SetBaseUrl, "", 270);
        baseUrl.FontFamily = Mono;
        AutomationProperties.SetName(baseUrl, "Base URL");
        var baseHint = Ui.Hint("");
        var baseProblem = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.WrapWholeWords, Foreground = Ui.Res("FreefallErrorBrush") };
        Border? baseCard = null;
        _loaders.Add(s =>
        {
            var chosen = ProviderCatalog.ByVendor(s.Provider);
            baseCard!.Visibility = chosen.Scripted || chosen.Vendor == "chatgpt" ? Visibility.Collapsed : Visibility.Visible;
            (baseUrl.PlaceholderText, baseHint.Text) = chosen.Vendor switch
            {
                "openai-compatible" => ("http://localhost:8000/v1", "Required: the address of your server, such as http://localhost:8000/v1."),
                "ollama" => ("Default", "Empty: Ollama on this PC at its usual address."),
                "lmstudio" => ("Default", "Empty: LM Studio's server on this PC at its usual address."),
                _ => ("Default", $"Empty: {chosen.Name}'s own API. A gateway or proxy that speaks the same API goes here."),
            };
            var problem = BaseUrlProblem(s);
            baseProblem.Text = problem ?? "";
            baseProblem.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        });
        baseCard = Card("Base URL", baseHint, baseUrl, baseProblem);
        p.Children.Add(baseCard);

        var cleartextCard = Card("Allow http:// to other computers",
            "For a server on your network or over Tailscale. Keys, screenshots and requests then travel unencrypted, so use it only " +
            "on a network you trust. Off: plain http:// only to this PC.",
            Toggle(s => s.AllowCleartextHttp, (s, v) => s.AllowCleartextHttp = v));
        _loaders.Add(s =>
        {
            var chosen = ProviderCatalog.ByVendor(s.Provider);
            cleartextCard.Visibility = chosen.Scripted || chosen.Vendor == "chatgpt" ? Visibility.Collapsed : Visibility.Visible;
            // After the base URL and the http choice are known: a new address lists its models.
            serverModels.Update(s);
        });
        p.Children.Add(cleartextCard);

        p.Children.Add(Section("API keys"));
        p.Children.Add(_keysPanel);
        p.Children.Add(Ui.Hint(
            "Keys stay in Windows Credential Manager and are never shown again. Freefall hands the keys a brain needs only to the brain it starts on this PC, " +
            "as that process's environment: never to files or logs. Saving or removing a key restarts that brain. A brain you start yourself uses its own environment."));
        _loaders.Add(s => RefreshKeys(s, force: false));
    }

    static string BaseUrl(AppSettings s) =>
        s.BaseUrls.TryGetValue(ProviderCatalog.ByVendor(s.Provider).Vendor, out var url) ? url : "";

    static void SetBaseUrl(AppSettings s, string url)
    {
        var vendor = ProviderCatalog.ByVendor(s.Provider).Vendor;
        if (url.Length == 0)
        {
            s.BaseUrls.Remove(vendor);
        }
        else
        {
            s.BaseUrls[vendor] = url;
        }
    }

    static string? BaseUrlProblem(AppSettings s)
    {
        var chosen = ProviderCatalog.ByVendor(s.Provider);
        if (chosen.Scripted || chosen.Vendor == "chatgpt")
        {
            return null;
        }
        var url = BaseUrl(s);
        if (url.Length == 0)
        {
            return chosen.Vendor == "openai-compatible" ? "Set the address of your server: the brain cannot reach it without one." : null;
        }
        return KeyChecker.BrainAllows(url, s.AllowCleartextHttp) ? null : ServerModels.RefusedAddress(url);
    }

    void CommitModel(string text)
    {
        var model = text.Trim();
        if (model != _host.Settings.Current.Model)
        {
            Save(s => s.Model = model);
        }
    }

    /// <summary>The provider's usual model and the benchmark's picks, matching what is typed.</summary>
    List<string> Suggestions(string typed)
    {
        var chosen = ProviderCatalog.ByVendor(_host.Settings.Current.Provider);
        var all = new List<string> { chosen.DefaultModel };
        if (_picks.Providers.TryGetValue(chosen.Vendor, out var picks))
        {
            all.AddRange(new[] { picks.BestOverall, picks.BestValue, picks.BestLocal }.OfType<ModelPick>().Select(x => x.Model));
        }
        return [.. all.Distinct(StringComparer.OrdinalIgnoreCase).Where(m => m.Contains(typed.Trim(), StringComparison.OrdinalIgnoreCase))];
    }

    async Task LoadPicksAsync()
    {
        var ct = _life.Token;
        try
        {
            var python = BrainService.Python(_host.Settings.Current, _host.AppDir);
            var picks = await Task.Run(() => ModelPicks.LoadAsync(python, new ProcessRunner(), ct), ct);
            if (!_closed)
            {
                _picks = picks;
                RefreshPicks(_host.Settings.Current);
            }
        }
        catch (OperationCanceledException)
        {
            // The window closed.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Without the benchmark's picks the usual defaults hold.
        }
    }

    void RefreshPicks(AppSettings s)
    {
        _picksPanel.Children.Clear();
        _picksPanel.Visibility = Visibility.Collapsed;
        if (ReferenceEquals(_picks, ModelPicks.Empty))
        {
            return;
        }
        var chosen = ProviderCatalog.ByVendor(s.Provider);
        var model = string.IsNullOrWhiteSpace(s.Model) ? chosen.DefaultModel : s.Model.Trim();
        _picksPanel.Visibility = Visibility.Visible;
        foreach (var line in _picks.Lines(chosen.Vendor, chosen.Name, model))
        {
            _picksPanel.Children.Add(Ui.Hint(line));
        }
        if (_picks.Unsafe(model))
        {
            _picksPanel.Children.Add(new TextBlock
            {
                Text = $"{model} failed a safety check in the planner benchmark.",
                FontSize = 12,
                TextWrapping = TextWrapping.WrapWholeWords,
                Foreground = Ui.Res("FreefallErrorBrush"),
            });
        }
    }

    // ---------------------------------------------------------------- keys

    /// <summary>One card per key the current choices need, then any other saved key (to remove).
    /// Rebuilt only when that list or what is saved changes, so a key being typed is kept.</summary>
    void RefreshKeys(AppSettings s, bool force)
    {
        if (_closed)
        {
            return;
        }
        var needed = ProviderCatalog.BrainKeys(s.Provider, s.LiveProvider, s.Decider, s.VoiceLocal ? null : s.Stt);
        var saved = ProviderCatalog.KeyEnvs.Where(_host.Secrets.Has).ToHashSet(StringComparer.Ordinal);
        var others = ProviderCatalog.KeyEnvs.Where(k => !needed.Contains(k) && saved.Contains(k)).ToList();
        var shown = string.Join(",", needed.Select(k => k + (saved.Contains(k) ? "+" : "-"))) + "|" + string.Join(",", others) + "|" + s.Provider;
        if (!force && shown == _keysShown)
        {
            return;
        }
        _keysShown = shown;
        _keysPanel.Children.Clear();
        if (needed.Count == 0)
        {
            _keysPanel.Children.Add(Ui.Hint($"{ProviderCatalog.ByVendor(s.Provider).Name} needs no key."));
        }
        foreach (var env in needed)
        {
            _keysPanel.Children.Add(KeyCard(env, Uses(s, env), saved.Contains(env)));
        }
        foreach (var env in others)
        {
            _keysPanel.Children.Add(KeyCard(env, "not used by your current choices", saved: true));
        }
    }

    static string Uses(AppSettings s, string env)
    {
        var uses = new List<string>();
        var chosen = ProviderCatalog.ByVendor(s.Provider);
        if (chosen.KeyEnv == env)
        {
            uses.Add($"the model ({chosen.Name})");
        }
        if (ProviderCatalog.LiveKey(s.LiveProvider) == env)
        {
            uses.Add("Live");
        }
        if (ProviderCatalog.SpecKey(s.Decider) == env)
        {
            uses.Add("the safety check");
        }
        if (!s.VoiceLocal && ProviderCatalog.SpecKey(s.Stt) == env)
        {
            uses.Add("speech to text");
        }
        return "for " + string.Join(", ", uses);
    }

    /// <summary>"OpenRouter key", "Deepgram key".</summary>
    static string KeyTitle(string env) =>
        (ProviderCatalog.All.FirstOrDefault(p => p.KeyEnv == env)?.Name ?? env switch
        {
            "DEEPGRAM_API_KEY" => "Deepgram",
            "DASHSCOPE_API_KEY" => "DashScope (Qwen)",
            "AI_GATEWAY_API_KEY" => "AI Gateway",
            _ => env,
        }) + " key";

    Border KeyCard(string env, string uses, bool saved)
    {
        var provider = ProviderCatalog.All.FirstOrDefault(p => p.KeyEnv == env);
        var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.WrapWholeWords, Foreground = Ui.Res("TextFillColorSecondaryBrush") };
        if (_keyNotes.TryGetValue(env, out var note))
        {
            status.Text = note;
        }
        status.Visibility = status.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var box = new PasswordBox { PlaceholderText = "Paste the key" };
        AutomationProperties.SetName(box, KeyTitle(env));
        var check = new Button { Content = "Check and save", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var anyway = new Button { Content = "Save anyway", Visibility = Visibility.Collapsed };
        var edit = new Grid { ColumnSpacing = 8 };
        edit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        edit.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        edit.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        edit.Children.Add(box);
        Grid.SetColumn(check, 1);
        edit.Children.Add(check);
        Grid.SetColumn(anyway, 2);
        edit.Children.Add(anyway);

        var savedMark = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        savedMark.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 12, Foreground = Ui.Res("FreefallOkBrush") });
        savedMark.Children.Add(new TextBlock { Text = "Saved" });
        var replace = new Button { Content = "Replace" };
        var remove = new Button { Content = "Remove" };
        AutomationProperties.SetName(replace, "Replace the " + KeyTitle(env));
        AutomationProperties.SetName(remove, "Remove the " + KeyTitle(env));
        var savedRow = Row(savedMark, replace, remove);
        void Show(bool isSaved)
        {
            savedRow.Visibility = isSaved ? Visibility.Visible : Visibility.Collapsed;
            edit.Visibility = isSaved ? Visibility.Collapsed : Visibility.Visible;
        }
        Show(saved);
        replace.Click += (_, _) =>
        {
            Show(false);
            box.Focus(FocusState.Programmatic);
        };
        remove.Click += (_, _) => RemoveKey(env);
        async void Check()
        {
            try
            {
                await CheckKeyAsync(env, box, check, anyway, status);
            }
            catch (Exception ex)
            {
                if (!_closed)
                {
                    status.Text = "The key was not saved: " + ex.Message;
                    status.Visibility = Visibility.Visible;
                }
            }
        }
        check.Click += (_, _) => Check();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                Check();
            }
        };
        anyway.Click += (_, _) => SaveUnchecked(env, box.Password, status);

        var hint = $"{env} · {uses}.";
        if (provider is { SelfHosted: true })
        {
            hint += " Optional: only if your server asks for one.";
        }
        else if (provider is { KeyHint.Length: > 0 })
        {
            hint += provider.KeyHint.Contains(':', StringComparison.Ordinal) ? " " + provider.KeyHint : " Get one at " + provider.KeyHint;
        }
        return Card(KeyTitle(env), hint, savedRow, edit, status);
    }

    async Task CheckKeyAsync(string env, PasswordBox box, Button check, Button anyway, TextBlock status)
    {
        var key = box.Password.Trim();
        if (key.Length == 0)
        {
            status.Text = "Paste a key first.";
            status.Visibility = Visibility.Visible;
            return;
        }
        var ct = _life.Token;
        check.IsEnabled = false;
        box.IsEnabled = false;
        anyway.Visibility = Visibility.Collapsed;
        status.Foreground = Ui.Res("TextFillColorSecondaryBrush");
        status.Text = "Checking the key with the company: one free request, nothing is billed…";
        status.Visibility = Visibility.Visible;
        try
        {
            var outcome = await KeyEntry.CheckAndSaveAsync(_checker, _host.Secrets, env, key, _host.Settings.Current, ct);
            if (_closed)
            {
                return;
            }
            if (outcome.Saved)
            {
                KeySaved(env, outcome.Message);
                return;
            }
            status.Text = outcome.Message;
            status.Foreground = Ui.Res(outcome.Refused ? "FreefallErrorBrush" : "FreefallWaitingBrush");
            anyway.Visibility = outcome.OfferSaveAnyway ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            // The window closed.
        }
        finally
        {
            if (!_closed)
            {
                check.IsEnabled = true;
                box.IsEnabled = true;
            }
        }
    }

    void SaveUnchecked(string env, string key, TextBlock status)
    {
        var outcome = KeyEntry.Save(_host.Secrets, env, key, "Saved in Windows Credential Manager without a check.");
        if (outcome.Saved)
        {
            KeySaved(env, outcome.Message);
        }
        else
        {
            status.Text = outcome.Message;
            status.Foreground = Ui.Res("FreefallErrorBrush");
        }
    }

    void KeySaved(string env, string message)
    {
        _keyNotes[env] = message;
        KeysChanged();
        RefreshKeys(_host.Settings.Current, force: true);
        _serverModels?.Reload();
    }

    void RemoveKey(string env)
    {
        try
        {
            _host.Secrets.Delete(env);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException)
        {
            ShowProblem("The key was not removed", e.Message);
            return;
        }
        _keyNotes[env] = "Removed from Windows Credential Manager.";
        KeysChanged();
        RefreshKeys(_host.Settings.Current, force: true);
        _serverModels?.Reload();
    }

    /// <summary>The brain gets keys only when it starts; before onboarding ends nothing runs yet.</summary>
    void KeysChanged()
    {
        if (_host.Settings.Current.Onboarded)
        {
            _host.KeysChanged();
        }
    }
}
