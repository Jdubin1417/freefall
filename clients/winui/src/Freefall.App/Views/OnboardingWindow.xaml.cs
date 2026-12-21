using Freefall.App.Shell;
using Freefall.Core.Brain;
using Freefall.Core.Providers;
using Freefall.Core.Settings;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Freefall.App.Views;

/// <summary>
/// First run (the Mac app's onboarding): Agent, What is sent, Permissions, Voice, then
/// an optional Practice. The page is saved in <see cref="AppSettings.OnboardingStep"/>,
/// so closing the window and opening Freefall again resumes there; only Finish (or the
/// practice run) marks Freefall as set up. The real consent is asked by the disclosure
/// window when the first session names its recipients.
/// </summary>
public sealed partial class OnboardingWindow : Window
{
    const string PracticeRequest = "Show me how to open Settings";

    readonly AppHost _host;
    readonly KeyChecker _checker = new();
    readonly ServerModelPicker _serverModels;
    readonly CancellationTokenSource _life = new();
    ModelPicks _picks = ModelPicks.Empty;
    string _step;
    bool _loading;
    bool _replacing;
    bool _closed;

    internal OnboardingWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();
        WindowHelper.Prepare(this, "Welcome to Freefall", host.Settings.Current.SeeFreefall);
        WindowHelper.Resize(this, 640, 560);
        WindowHelper.Center(this);
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.IsMaximizable = false;
        }
        Ui.Fill(ProviderBox, ProviderCatalog.All.Select(x => (x.Vendor, x.Name)));
        Ui.Fill(SttBox, ProviderCatalog.SttChoices);
        _serverModels = new ServerModelPicker(host);
        ServerModelsHost.Children.Add(_serverModels.Root);
        DemoBar.Message = ModelPicks.DemoNotice;
        foreach (var _ in OnboardingFlow.Steps)
        {
            Dots.Children.Add(new Ellipse { Width = 8, Height = 8, StrokeThickness = 1 });
        }
        _step = OnboardingFlow.Resume(host.Settings.Current.OnboardingStep);
        Refresh();
        Go(_step, save: false);
        host.Settings.Changed += OnSettingsChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            host.Settings.Changed -= OnSettingsChanged;
            _life.Cancel();
            _life.Dispose();
            _checker.Dispose();
            _serverModels.Dispose();
        };
        _ = LoadPicksAsync();
    }

    // ---------------------------------------------------------------- pages

    void Go(string step, bool save = true)
    {
        _step = step;
        AgentPage.Visibility = Show(step == OnboardingFlow.Agent);
        SharePage.Visibility = Show(step == OnboardingFlow.Share);
        PermissionsPage.Visibility = Show(step == OnboardingFlow.Permissions);
        VoicePage.Visibility = Show(step == OnboardingFlow.Voice);
        PracticePage.Visibility = Show(step == OnboardingFlow.Practice);
        PositionText.Text = OnboardingFlow.Position(step);
        (TitleText.Text, SubtitleText.Text) = step switch
        {
            OnboardingFlow.Agent => ("Pick your agent",
                "It plans every step. Pick a company and paste its key, run a model on this PC, or look around with the Demo model."),
            OnboardingFlow.Share => ("What is sent, and to whom", "Nothing leaves this PC until you agree."),
            OnboardingFlow.Permissions => ("Let Freefall hear and act", "What Windows shows and allows while Freefall works."),
            OnboardingFlow.Voice => ("Talk to it", "Hold the talk keys and speak. Answers appear written on screen."),
            _ => ("Try it safely", "Optional. Nothing on your PC is clicked."),
        };
        BackButton.Visibility = Show(OnboardingFlow.Back(step) is not null);
        var skip = OnboardingFlow.SkipTarget(step);
        SkipButton.Visibility = Show(skip is not null);
        if (skip is not null)
        {
            ToolTipService.SetToolTip(SkipButton, $"Keeps the defaults and goes to {OnboardingFlow.Name(skip)}");
        }
        ContinueButton.Content = OnboardingFlow.Next(step) is null ? "Finish" : "Continue";
        var at = OnboardingFlow.Steps.ToList().IndexOf(step);
        for (var i = 0; i < Dots.Children.Count; i++)
        {
            var dot = (Ellipse)Dots.Children[i];
            dot.Fill = i == at ? Ui.Res("FreefallAccentBrush") : i < at ? Ui.Res("TextFillColorTertiaryBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            dot.Stroke = i == at ? Ui.Res("FreefallAccentBrush") : Ui.Res("TextFillColorTertiaryBrush");
        }
        PageScroll.ChangeView(null, 0, null, disableAnimation: true);
        if (save && _host.Settings.Current.OnboardingStep != step)
        {
            Save(s => s.OnboardingStep = step);
        }
    }

    static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    void OnContinue(object sender, RoutedEventArgs e)
    {
        if (OnboardingFlow.Next(_step) is { } next)
        {
            Go(next);
        }
        else
        {
            Finish();
        }
    }

    void OnBack(object sender, RoutedEventArgs e)
    {
        if (OnboardingFlow.Back(_step) is { } back)
        {
            Go(back);
        }
    }

    void OnSkip(object sender, RoutedEventArgs e)
    {
        if (OnboardingFlow.SkipTarget(_step) is { } target)
        {
            Go(target);
        }
    }

    /// <summary>Freefall is set up: it connects (the disclosure asks first) and shows the command box.</summary>
    bool Finish()
    {
        try
        {
            _host.Onboarded();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowProblem("Setup is not finished", "Freefall could not save its settings: " + e.Message);
            return false;
        }
        Close();
        return true;
    }

    void OnPractice(object sender, RoutedEventArgs e)
    {
        if (_host.Settings.Current.Mode != "dry-run" && !Save(s => s.Mode = "dry-run"))
        {
            return;
        }
        var session = _host.Session;
        if (Finish())
        {
            // Waits for the disclosure's yes like any request.
            session.Submit(PracticeRequest);
        }
    }

    // ---------------------------------------------------------------- settings <-> controls

    void OnSettingsChanged(AppSettings next)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            Refresh();
        }
        else
        {
            DispatcherQueue.TryEnqueue(Refresh);
        }
    }

    void Refresh()
    {
        if (_closed)
        {
            return;
        }
        var s = _host.Settings.Current;
        var p = ProviderCatalog.ByVendor(s.Provider);
        _loading = true;
        try
        {
            Ui.Select(ProviderBox, p.Vendor);
            ProviderHint.Text = p.KeyHint;
            KeyPanel.Visibility = Show(p.KeyEnv is not null);
            if (p.KeyEnv is { } env)
            {
                var saved = _host.Secrets.Has(env);
                KeyEdit.Visibility = Show(!saved || _replacing);
                KeySavedRow.Visibility = Show(saved && !_replacing);
                KeyBox.PlaceholderText = p.SelfHosted ? "Optional: your server's key, if it asks for one" : $"Paste your {p.Name} key";
                AutomationProperties.SetName(KeyBox, $"{p.Name} API key");
            }
            RefreshServer(s, p);
            LocalText.Text = p.Vendor switch
            {
                "ollama" => "Install Ollama, then run: ollama pull qwen3-vl:4b-instruct",
                "lmstudio" => "Start LM Studio's local server with a vision model loaded, such as qwen3-vl-4b.",
                "chatgpt" => "Uses your own Codex CLI: install it, then run codex login. No API key.",
                _ => "",
            };
            LocalText.Visibility = Show(LocalText.Text.Length > 0);
            Ui.Open(DemoBar, p.Scripted);
            DemoLink.Visibility = Show(!p.Scripted);
            RefreshPicks(s, p);
            PicksPanel.Visibility = Show(PicksPanel.Children.Count > 0);
            RecipientsText.Text = Recipients(p);
            TalkText.Text = string.IsNullOrWhiteSpace(s.TalkShortcut) ? "No talk shortcut is set." : $"Hold {s.TalkShortcut} to talk, in any app.";
            Ui.Select(SttBox, s.Stt);
            VoiceLocalToggle.IsOn = s.VoiceLocal;
            SpeakToggle.IsOn = s.SpeakReplies;
            StartToggle.IsOn = s.StartAtLogin;
        }
        finally
        {
            _loading = false;
        }
    }

    static string Recipients(Provider p) => p switch
    {
        { Scripted: true } => "Nobody: the Demo model runs on this PC and sends nothing.",
        { Vendor: "openai-compatible" } => "Your server, at the address you set.",
        { SelfHosted: true } => $"Nobody else: {p.Name} runs on this PC.",
        { Vendor: "chatgpt" } => "OpenAI, through your own Codex CLI.",
        _ => $"{p.Name}, the company of the model you picked.",
    };

    /// <summary>The server panel for a provider the user runs: its address, the http choice, its models.</summary>
    void RefreshServer(AppSettings s, Provider p)
    {
        var lists = ServerModels.Lists(p);
        ServerPanel.Visibility = Show(lists);
        if (!lists)
        {
            return;
        }
        var url = s.BaseUrls.TryGetValue(p.Vendor, out var set) ? set : "";
        if (ServerUrlBox.FocusState == FocusState.Unfocused && ServerUrlBox.Text != url)
        {
            ServerUrlBox.Text = url;
        }
        ServerUrlBox.PlaceholderText = ServerModels.BaseFor(new AppSettings(), p) ?? "http://127.0.0.1:8080/v1";
        CleartextBox.IsChecked = s.AllowCleartextHttp;
        var problem = url.Length == 0
            ? p.Vendor == "openai-compatible" ? "Required: the address of your server, such as http://127.0.0.1:8080/v1." : null
            : KeyChecker.BrainAllows(url, s.AllowCleartextHttp) ? null : ServerModels.RefusedAddress(url);
        ServerUrlProblem.Text = problem ?? "";
        ServerUrlProblem.Visibility = Show(problem is not null);
        _serverModels.Update(s);
    }

    void CommitServerUrl()
    {
        var p = ProviderCatalog.ByVendor(_host.Settings.Current.Provider);
        var url = ServerUrlBox.Text.Trim();
        var current = _host.Settings.Current.BaseUrls.TryGetValue(p.Vendor, out var set) ? set : "";
        if (url != current)
        {
            Save(s =>
            {
                if (url.Length == 0)
                {
                    s.BaseUrls.Remove(p.Vendor);
                }
                else
                {
                    s.BaseUrls[p.Vendor] = url;
                }
            });
        }
    }

    void OnServerUrlLostFocus(object sender, RoutedEventArgs e) => CommitServerUrl();

    void OnServerUrlKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            CommitServerUrl();
        }
    }

    void OnCleartext(object sender, RoutedEventArgs e)
    {
        var on = CleartextBox.IsChecked == true;
        if (!_loading && on != _host.Settings.Current.AllowCleartextHttp)
        {
            Save(s => s.AllowCleartextHttp = on);
        }
    }

    bool Save(Action<AppSettings> change)
    {
        try
        {
            _host.Settings.Update(change);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowProblem("Not saved", "Freefall could not write its settings file: " + e.Message);
            return false;
        }
    }

    void ShowProblem(string title, string message)
    {
        ProblemBar.Title = title;
        ProblemBar.Message = message;
        ProblemBar.IsOpen = true;
    }

    // ---------------------------------------------------------------- agent

    void OnProvider(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || Ui.Selected(ProviderBox) is not { } vendor || vendor == ProviderCatalog.ByVendor(_host.Settings.Current.Provider).Vendor)
        {
            return;
        }
        UseProvider(vendor);
    }

    void OnUseDemo(object sender, RoutedEventArgs e) => UseProvider("fake");

    void UseProvider(string vendor)
    {
        var chosen = ProviderCatalog.ByVendor(vendor);
        var model = _picks.PreselectedModel(chosen);
        _replacing = false;
        KeyBox.Password = "";
        KeyStatus.Visibility = Visibility.Collapsed;
        SaveAnywayButton.Visibility = Visibility.Collapsed;
        Save(s =>
        {
            s.Provider = chosen.Vendor;
            s.Model = model == chosen.DefaultModel ? "" : model;
        });
    }

    void OnReplaceKey(object sender, RoutedEventArgs e)
    {
        _replacing = true;
        Refresh();
        KeyBox.Focus(FocusState.Programmatic);
    }

    void OnKeyBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            OnCheckKey(sender, e);
        }
    }

    async void OnCheckKey(object sender, RoutedEventArgs e)
    {
        var p = ProviderCatalog.ByVendor(_host.Settings.Current.Provider);
        if (p.KeyEnv is not { } env)
        {
            return;
        }
        var key = KeyBox.Password.Trim();
        if (key.Length == 0)
        {
            KeyMessage("Paste the key first.", error: false);
            return;
        }
        var ct = _life.Token;
        SetKeyBusy(true);
        SaveAnywayButton.Visibility = Visibility.Collapsed;
        KeyMessage($"Checking the key with {p.Name}: one free request, nothing is billed…", error: false);
        try
        {
            var outcome = await KeyEntry.CheckAndSaveAsync(_checker, _host.Secrets, env, key, _host.Settings.Current, ct);
            if (_closed)
            {
                return;
            }
            if (outcome.Saved)
            {
                KeySaved(outcome.Message);
            }
            else
            {
                KeyMessage(outcome.Message, outcome.Refused);
                SaveAnywayButton.Visibility = Show(outcome.OfferSaveAnyway);
            }
        }
        catch (OperationCanceledException)
        {
            // The window closed.
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                KeyMessage("The key was not saved: " + ex.Message, error: true);
            }
        }
        finally
        {
            if (!_closed)
            {
                SetKeyBusy(false);
            }
        }
    }

    void OnSaveAnyway(object sender, RoutedEventArgs e)
    {
        if (ProviderCatalog.ByVendor(_host.Settings.Current.Provider).KeyEnv is not { } env)
        {
            return;
        }
        var outcome = KeyEntry.Save(_host.Secrets, env, KeyBox.Password, "Saved in Windows Credential Manager without a check.");
        if (outcome.Saved)
        {
            KeySaved(outcome.Message);
        }
        else
        {
            KeyMessage(outcome.Message, error: true);
        }
    }

    void KeySaved(string message)
    {
        KeyBox.Password = "";
        _replacing = false;
        SaveAnywayButton.Visibility = Visibility.Collapsed;
        if (_host.Settings.Current.Onboarded)
        {
            // Onboarding again: the running brain gets keys only when it starts.
            _host.KeysChanged();
        }
        Refresh();
        _serverModels.Reload();
        KeyMessage(message, error: false);
    }

    void KeyMessage(string text, bool error)
    {
        KeyStatus.Text = text;
        KeyStatus.Foreground = Ui.Res(error ? "FreefallErrorBrush" : "TextFillColorSecondaryBrush");
        KeyStatus.Visibility = Visibility.Visible;
    }

    void SetKeyBusy(bool busy)
    {
        KeyBox.IsEnabled = !busy;
        CheckButton.IsEnabled = !busy;
        ProviderBox.IsEnabled = !busy;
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
                Refresh();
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

    void RefreshPicks(AppSettings s, Provider p)
    {
        PicksPanel.Children.Clear();
        if (ReferenceEquals(_picks, ModelPicks.Empty) || p.Scripted)
        {
            return;
        }
        var model = string.IsNullOrWhiteSpace(s.Model) ? p.DefaultModel : s.Model.Trim();
        PicksPanel.Children.Add(Ui.Hint($"Model: {model}. Change it later in Settings > Models."));
        foreach (var line in _picks.Lines(p.Vendor, p.Name, model))
        {
            PicksPanel.Children.Add(Ui.Hint(line));
        }
    }

    // ---------------------------------------------------------------- permissions, voice, practice

    async void OnMicSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            await Ui.OpenAsync(new Uri("ms-settings:privacy-microphone"));
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                ShowProblem("Windows Settings did not open", ex.Message + " Open Settings > Privacy & security > Microphone yourself.");
            }
        }
    }

    void OnStt(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && Ui.Selected(SttBox) is { } stt && stt != _host.Settings.Current.Stt)
        {
            Save(s => s.Stt = stt);
        }
    }

    void OnVoiceLocal(object sender, RoutedEventArgs e)
    {
        if (!_loading && VoiceLocalToggle.IsOn != _host.Settings.Current.VoiceLocal)
        {
            var on = VoiceLocalToggle.IsOn;
            Save(s => s.VoiceLocal = on);
        }
    }

    void OnSpeak(object sender, RoutedEventArgs e)
    {
        if (!_loading && SpeakToggle.IsOn != _host.Settings.Current.SpeakReplies)
        {
            var on = SpeakToggle.IsOn;
            Save(s => s.SpeakReplies = on);
        }
    }

    void OnTestVoice(object sender, RoutedEventArgs e) => _host.Voice.Speak("This is how Freefall reads its answers out loud.");

    void OnStartAtLogin(object sender, RoutedEventArgs e)
    {
        if (!_loading && StartToggle.IsOn != _host.Settings.Current.StartAtLogin)
        {
            var on = StartToggle.IsOn;
            Save(s => s.StartAtLogin = on);
        }
    }
}
