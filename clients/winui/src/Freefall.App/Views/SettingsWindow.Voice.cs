using Freefall.Core.Providers;
using Freefall.Voice;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Freefall.App.Views;

/// <summary>Settings > Voice: push to talk, speech to text, Live, the microphone and spoken replies.</summary>
public sealed partial class SettingsWindow
{
    /// <summary>The languages speech to text is told about (the Mac app's list); empty: detect.</summary>
    static readonly (string Value, string Label)[] Languages =
    [
        ("", "Detect automatically"), ("en", "English"), ("es", "Spanish"), ("fr", "French"), ("de", "German"),
        ("pt", "Portuguese (Brazil)"), ("ar", "Arabic"), ("hi", "Hindi"), ("zh", "Chinese"), ("ja", "Japanese"),
        ("ko", "Korean"), ("ru", "Russian"),
    ];

    readonly ComboBox _micBox = new() { MinWidth = 240 };
    readonly ComboBox _voiceBox = new() { MinWidth = 240 };
    DispatcherQueueTimer? _rateTimer;
    bool _devicesLoaded;

    void BuildVoice()
    {
        var p = VoicePage;
        p.Children.Add(Section("Push to talk"));
        var talkText = Ui.Hint("");
        _loaders.Add(s => talkText.Text = string.IsNullOrWhiteSpace(s.TalkShortcut)
            ? "No talk shortcut is set."
            : $"Hold {s.TalkShortcut} to talk, in any app. Let go to send.");
        var change = new HyperlinkButton { Content = "Change the shortcut" };
        change.Click += (_, _) => ShowPage("shortcuts");
        p.Children.Add(Card("Talk", talkText, change));

        p.Children.Add(Section("Speech to text"));
        p.Children.Add(Card("Speech to text", "Turns what you say into the text of your request. Off: push to talk is off.",
            Choice(ProviderCatalog.SttChoices, s => s.Stt, (s, v) => s.Stt = v, 280)));
        p.Children.Add(Card("Language", "The language you speak. It goes to speech to text and tells the model how to read your request.",
            Choice(Languages, s => s.SttLanguage, (s, v) => s.SttLanguage = v, 200)));
        p.Children.Add(Card("Voice stays on this PC",
            "Speech becomes text on this PC: hosted speech to text is not used and Live is refused. The text of your request still goes to the model you picked.",
            Toggle(s => s.VoiceLocal, (s, v) => s.VoiceLocal = v)));

        p.Children.Add(Section("Live"));
        var live = Choice(ProviderCatalog.LiveChoices, s => s.LiveProvider, (s, v) => s.LiveProvider = v, 200);
        var liveHint = Ui.Hint("");
        _loaders.Add(s =>
        {
            live.IsEnabled = !s.VoiceLocal;
            liveHint.Text = s.VoiceLocal
                ? "Off while your voice stays on this PC."
                : "Live talks back and forth while it watches your screen. It streams your microphone and screen to this company while it is on, and needs its key (Models).";
        });
        p.Children.Add(Card("Live voice model", liveHint, live));
        p.Children.Add(Card("Live speaks back", "Off: Live answers in writing only.", Toggle(s => s.LiveSpeak, (s, v) => s.LiveSpeak = v)));

        p.Children.Add(Section("Microphone"));
        var refresh = IconButton("\uE72C", "Refresh the list of microphones");
        refresh.Click += (_, _) => LoadVoiceDevices();
        AutomationProperties.SetName(_micBox, "Microphone");
        _loaders.Add(s =>
        {
            if (_devicesLoaded)
            {
                SelectMic(s.MicDevice);
            }
        });
        _micBox.SelectionChanged += (_, _) =>
        {
            if (!_loading && Ui.Selected(_micBox) is { } id && id != _host.Settings.Current.MicDevice)
            {
                Save(s => s.MicDevice = id);
            }
        };
        p.Children.Add(Card("Microphone",
            "Opens only while you hold the talk keys, and stays open while Live is on. An unplugged microphone falls back to the Windows default.",
            Row(_micBox, refresh)));

        p.Children.Add(Section("Spoken replies"));
        p.Children.Add(Card("Speak replies", "Off by default. Answers are always written on screen; this also reads them out loud, on this PC.",
            Toggle(s => s.SpeakReplies, (s, v) => s.SpeakReplies = v)));
        AutomationProperties.SetName(_voiceBox, "Voice");
        _loaders.Add(s =>
        {
            if (_devicesLoaded)
            {
                Ui.Select(_voiceBox, s.VoiceName);
            }
        });
        _voiceBox.SelectionChanged += (_, _) =>
        {
            if (!_loading && Ui.Selected(_voiceBox) is { } v && v != _host.Settings.Current.VoiceName)
            {
                Save(s => s.VoiceName = v);
            }
        };
        p.Children.Add(Card("Voice", "The Windows voice that reads replies.", _voiceBox));

        var rate = new Slider { Minimum = 0, Maximum = 1, StepFrequency = 0.05, Width = 170 };
        AutomationProperties.SetName(rate, "Speech rate");
        _rateTimer = DispatcherQueue.CreateTimer();
        _rateTimer.Interval = TimeSpan.FromMilliseconds(300);
        _rateTimer.IsRepeating = false;
        _rateTimer.Tick += (_, _) =>
        {
            var v = Math.Round(rate.Value, 2);
            if (!_closed && Math.Abs(v - _host.Settings.Current.VoiceRate) > 0.001)
            {
                Save(s => s.VoiceRate = v);
            }
        };
        _loaders.Add(s =>
        {
            if (!_rateTimer.IsRunning)
            {
                rate.Value = Math.Clamp(s.VoiceRate, 0, 1);
            }
        });
        rate.ValueChanged += (_, _) =>
        {
            if (!_loading)
            {
                _rateTimer.Stop();
                _rateTimer.Start();
            }
        };
        p.Children.Add(Card("Speed", "How fast replies are read.", Row(Ui.Hint("Slow"), rate, Ui.Hint("Fast"))));
        var test = new Button { Content = "Play a test reply" };
        test.Click += (_, _) => _host.Voice.Speak("This is how Freefall reads its answers out loud.");
        p.Children.Add(Card("Test", "Reads one sample line with this voice and speed. No microphone needed.", test));
    }

    /// <summary>The microphones and voices installed now (read when the Voice page first shows, and on refresh).</summary>
    void LoadVoiceDevices()
    {
        var s = _host.Settings.Current;
        IReadOnlyList<(string Id, string Name)> mics;
        try
        {
            mics = VoiceController.Microphones();
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            mics = [];
            ShowProblem("Microphones could not be listed", e.Message);
        }
        IReadOnlyList<string> voices;
        try
        {
            voices = VoiceController.SystemVoices();
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            voices = [];
        }
        _loading = true;
        try
        {
            Ui.Fill(_micBox, [("", "Windows default"), .. mics.Select(m => (m.Id, m.Name))]);
            Ui.Fill(_voiceBox, [("", "Windows default"), .. voices.Select(v => (v, v))]);
            _devicesLoaded = true;
            SelectMic(s.MicDevice);
            Ui.Select(_voiceBox, s.VoiceName);
        }
        finally
        {
            _loading = false;
        }
    }

    void SelectMic(string id)
    {
        if (!_micBox.Items.OfType<ComboBoxItem>().Any(i => string.Equals(i.Tag as string, id, StringComparison.Ordinal)))
        {
            // A chosen microphone that is unplugged: kept, and the default is used meanwhile.
            _micBox.Items.Add(new ComboBoxItem { Content = "Not connected (Windows default meanwhile)", Tag = id });
        }
        Ui.Select(_micBox, id);
    }
}
