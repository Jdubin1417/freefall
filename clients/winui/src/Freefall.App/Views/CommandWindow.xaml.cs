using System.Globalization;
using Freefall.App.Shell;
using Freefall.Core.Protocol;
using Freefall.Core.Session;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Freefall.App.Views;

/// <summary>
/// The command box (the Mac app's popover): status, what is shared, the ask
/// field with hold-to-talk and Live, the mode, a pending confirmation, the
/// running task and its steps, the answer, and recent tasks. It hides when
/// it loses focus, like a flyout, unless a confirmation is waiting.
/// </summary>
public sealed partial class CommandWindow : Window
{
    readonly AppHost _host;
    readonly DispatcherQueueTimer _tick;
    bool _updatingMode;
    bool _micHeld;

    internal CommandWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();
        WindowHelper.Prepare(this, "Freefall", host.Settings.Current.SeeFreefall);
        WindowHelper.MakeFlyout(this);
        WindowHelper.Resize(this, 420, 660);
        AppWindow.Closing += (_, e) =>
        {
            e.Cancel = true;
            HideBox();
        };
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated && _host.Session.Confirm is null && !_micHeld)
            {
                HideBox();
            }
        };
        _tick = DispatcherQueue.CreateTimer();
        _tick.Interval = TimeSpan.FromMilliseconds(250);
        _tick.Tick += (_, _) => Tick();
        _host.Session.StateChanged += Refresh;
        _host.Voice.Changed += RefreshVoice;
        _host.Settings.Changed += _ => Refresh();
        Refresh();
    }

    internal void ShowBox(bool nearTray)
    {
        Refresh();
        if (nearTray)
        {
            WindowHelper.PlaceNearTray(this);
        }
        else
        {
            WindowHelper.Center(this);
        }
        WindowHelper.Show(this);
        AskBox.Focus(FocusState.Programmatic);
    }

    internal void HideBox()
    {
        AppWindow.Hide();
    }

    // ---------------------------------------------------------------- state -> view

    void Refresh()
    {
        var s = _host.Session;
        var settings = _host.Settings.Current;
        StatusText.Text = StatusLine.Status(s);
        StatusDot.Fill = StatusLine.Tone(s) switch
        {
            "busy" => (Brush)Application.Current.Resources["FreefallAccentBrush"],
            "waiting" => (Brush)Application.Current.Resources["FreefallWaitingBrush"],
            "ok" => (Brush)Application.Current.Resources["FreefallOkBrush"],
            "error" => (Brush)Application.Current.Resources["FreefallErrorBrush"],
            _ => new SolidColorBrush(Colors.Gray),
        };
        SharingText.Text = _host.NativeProblem ?? StatusLine.Sharing(s);
        ShortcutText.Text = settings.TalkShortcut;
        ShortcutHint.Visibility = string.IsNullOrWhiteSpace(settings.TalkShortcut) ? Visibility.Collapsed : Visibility.Visible;

        RefreshMode(settings);
        RefreshProblem(s);
        RefreshConfirm(s);
        RefreshTask(s);
        RefreshAnswer(s);
        RefreshRecent(s);
        RefreshVoice();
        var animating = s.Confirm is not null || s.CurrentTask is { Running: true };
        if (animating && !_tick.IsRunning)
        {
            _tick.Start();
        }
        else if (!animating && _tick.IsRunning)
        {
            _tick.Stop();
        }
    }

    void RefreshMode(Core.Settings.AppSettings settings)
    {
        _updatingMode = true;
        var privateApp = settings.CaptureMode == "app" && !string.IsNullOrWhiteSpace(settings.PrivateApp);
        BackgroundItem.IsEnabled = privateApp;
        DriveItem.IsEnabled = settings.DriveConsent;
        var mode = settings.EffectiveMode;
        ModeBar.SelectedItem = mode switch
        {
            "background" => BackgroundItem,
            "guide" => GuideItem,
            "drive" => DriveItem,
            _ => DryRunItem,
        };
        var text = StatusLine.ModeDescription(mode);
        if (settings.Mode != mode)
        {
            // The picked mode cannot run yet: say why.
            text = settings.Mode switch
            {
                "background" => "Background acts in one app: pick it in Settings > Privacy. Dry-run until then.",
                "drive" => "Drive needs your consent: Settings > Safety > Allow Drive mode. Dry-run until then.",
                _ => text + " (the Demo model only plans)",
            };
        }
        ModeText.Text = text;
        _updatingMode = false;
    }

    void RefreshProblem(SessionController s)
    {
        if (s.Problem is { } p)
        {
            ProblemBar.Title = p.Short;
            ProblemBar.Message = p.Full == p.Short ? "" : p.Full;
            ProblemBar.IsOpen = true;
        }
        else if (_host.NativeProblem is { } native)
        {
            ProblemBar.Title = "Freefall cannot start";
            ProblemBar.Message = native;
            ProblemBar.Severity = InfoBarSeverity.Error;
            ProblemBar.IsOpen = true;
        }
        else if (s.Connection == Connection.Unreachable)
        {
            ProblemBar.Title = "Can't reach the brain";
            ProblemBar.Message = s.ConnectionDetail ?? "";
            ProblemBar.Severity = InfoBarSeverity.Error;
            ProblemBar.IsOpen = true;
        }
        else
        {
            ProblemBar.IsOpen = false;
        }
    }

    void RefreshConfirm(SessionController s)
    {
        if (s.Confirm is { } c)
        {
            ConfirmText.Text = c.Summary;
            ConfirmCard.Visibility = Visibility.Visible;
            TickConfirm(c);
        }
        else
        {
            ConfirmCard.Visibility = Visibility.Collapsed;
        }
    }

    void TickConfirm(PendingConfirm c)
    {
        var left = Math.Max(0, c.Seconds - (DateTimeOffset.Now - c.Asked).TotalSeconds);
        ConfirmProgress.Value = c.Seconds > 0 ? left / c.Seconds : 0;
        ConfirmLeft.Text = left > 0 ? $"in {Math.Ceiling(left).ToString(CultureInfo.CurrentCulture)} s, unless you cancel" : "No answer: not done";
    }

    void RefreshTask(SessionController s)
    {
        var t = s.CurrentTask;
        if (t is null)
        {
            NowSection.Visibility = Visibility.Collapsed;
            return;
        }
        NowSection.Visibility = Visibility.Visible;
        NowHeader.Text = t.Running ? "Now" : t.State == "done" ? "Done" : "Stopped";
        TaskTitle.Text = t.Title;
        StopButton.Visibility = t.Running ? Visibility.Visible : Visibility.Collapsed;
        TickElapsed(t);
        StepsPanel.Children.Clear();
        foreach (var step in t.Steps.TakeLast(12))
        {
            StepsPanel.Children.Add(StepRow(step));
        }
        if (s.LiveOn && (s.UserTranscript ?? s.AgentTranscript) is not null)
        {
            LiveText.Text = $"You: {s.UserTranscript}\nFreefall: {s.AgentTranscript}";
            LiveText.Visibility = Visibility.Visible;
        }
        else
        {
            LiveText.Visibility = Visibility.Collapsed;
        }
    }

    void TickElapsed(TaskView t)
    {
        var elapsed = (t.Ended ?? DateTimeOffset.Now) - t.Started;
        TaskElapsed.Text = $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
    }

    static Grid StepRow(StepView step)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        FrameworkElement mark = step.Status switch
        {
            "running" => new ProgressRing { Width = 14, Height = 14, IsActive = true },
            "ok" => new FontIcon { Glyph = "\uE73E", FontSize = 14, Foreground = (Brush)Application.Current.Resources["FreefallAccentBrush"] },
            "failed" => new FontIcon { Glyph = "\uE711", FontSize = 14, Foreground = (Brush)Application.Current.Resources["FreefallErrorBrush"] },
            _ => new FontIcon { Glyph = "\uEA3A", FontSize = 14, Foreground = new SolidColorBrush(Colors.Gray) },
        };
        mark.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(mark);
        var text = new TextBlock
        {
            Text = step.Error is null ? StepWords.For(step.Line) : $"{StepWords.For(step.Line)} — {step.Error}",
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = step.Status == "running" ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        };
        ToolTipService.SetToolTip(text, step.Error is null ? step.Line : $"{step.Line}\n{step.Error}");
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var totalMs = step.Timings.Where(v => v is not null).Sum(v => v!.Value);
        if (totalMs > 0)
        {
            var time = new TextBlock
            {
                Text = $"{(totalMs / 1000).ToString("0.0", CultureInfo.CurrentCulture)} s",
                FontFamily = new FontFamily("Consolas"),
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            };
            Grid.SetColumn(time, 2);
            row.Children.Add(time);
        }
        return row;
    }

    void RefreshAnswer(SessionController s)
    {
        if (s.Answer is { Length: > 0 } answer)
        {
            AnswerText.Text = answer;
            AnswerCard.Visibility = Visibility.Visible;
        }
        else
        {
            AnswerCard.Visibility = Visibility.Collapsed;
        }
    }

    void RefreshRecent(SessionController s)
    {
        RecentPanel.Children.Clear();
        foreach (var t in s.Recent.Where(r => !ReferenceEquals(r, s.CurrentTask)).Take(4))
        {
            var b = new HyperlinkButton
            {
                Content = $"{(t.State == "done" ? "✓" : "■")}  {t.Title}",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(4, 2, 4, 2),
            };
            ToolTipService.SetToolTip(b, "Ask again");
            var request = t.Request.Length > 0 ? t.Request : t.Title;
            b.Click += (_, _) => AskBox.Text = request;
            RecentPanel.Children.Add(b);
        }
        RecentSection.Visibility = RecentPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void RefreshVoice()
    {
        var v = _host.Voice;
        MicIcon.Glyph = v.Listening ? "\uE720" : "\uE720";
        MicButton.Background = v.Listening
            ? (Brush)Application.Current.Resources["FreefallAccentBrush"]
            : (Brush)Application.Current.Resources["ControlFillColorDefaultBrush"];
        MicIcon.Foreground = v.Listening ? new SolidColorBrush(Colors.White) : (Brush)Application.Current.Resources["FreefallAccentBrush"];
        LiveButton.IsChecked = _host.Session.LiveOn;
        if (v.MicProblem is { } problem)
        {
            ToolTipService.SetToolTip(MicButton, problem);
        }
    }

    void Tick()
    {
        var s = _host.Session;
        if (s.Confirm is { } c)
        {
            TickConfirm(c);
        }
        if (s.CurrentTask is { } t)
        {
            TickElapsed(t);
        }
    }

    // ---------------------------------------------------------------- input

    void Submit()
    {
        var text = AskBox.Text.Trim();
        if (text.Length == 0)
        {
            return;
        }
        AskBox.Text = "";
        _host.Session.Submit(text);
    }

    void OnAskKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            Submit();
        }
    }

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && _host.Session.Confirm is null)
        {
            e.Handled = true;
            HideBox();
        }
    }

    void OnMicDown(object sender, PointerRoutedEventArgs e)
    {
        if (_micHeld)
        {
            return;
        }
        _micHeld = true;
        MicButton.CapturePointer(e.Pointer);
        _host.Voice.TalkDown();
    }

    void OnMicUp(object sender, PointerRoutedEventArgs e)
    {
        if (!_micHeld)
        {
            return;
        }
        _micHeld = false;
        _host.Voice.TalkUp();
    }

    void OnLive(object sender, RoutedEventArgs e) => _host.Voice.ToggleLive();

    void OnModeChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_updatingMode || sender.SelectedItem is not SelectorBarItem { Tag: string mode })
        {
            return;
        }
        if (mode != _host.Settings.Current.Mode)
        {
            _host.Settings.Update(s => s.Mode = mode);
        }
    }

    void OnConfirmNow(object sender, RoutedEventArgs e)
    {
        if (_host.Session.Confirm is { } c)
        {
            _host.Session.Approve(c.Id);
        }
    }

    void OnConfirmCancel(object sender, RoutedEventArgs e)
    {
        if (_host.Session.Confirm is { } c)
        {
            _host.Session.Deny(c.Id);
        }
    }

    void OnStop(object sender, RoutedEventArgs e) => _host.Session.Stop();

    void OnAnswerCopy(object sender, RoutedEventArgs e) => CopyText(AnswerText.Text);

    void OnAnswerInsert(object sender, RoutedEventArgs e)
    {
        HideBox(); // the answer goes to the app in front, not to this box
        _host.Session.InsertAnswer(AnswerText.Text);
    }

    void OnAnswerDismiss(object sender, RoutedEventArgs e) => AnswerCard.Visibility = Visibility.Collapsed;

    void OnProblemClosed(InfoBar sender, InfoBarClosedEventArgs args) => sender.Severity = InfoBarSeverity.Warning;

    void OnCopyReport(object sender, RoutedEventArgs e) => CopyText(_host.ReportText());

    void OnSettings(object sender, RoutedEventArgs e)
    {
        HideBox();
        _host.ShowSettings();
    }

    void OnHistory(object sender, RoutedEventArgs e)
    {
        HideBox();
        _host.ShowHistory();
    }

    void OnQuit(object sender, RoutedEventArgs e) => _host.Quit();

    internal static void CopyText(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }
}
