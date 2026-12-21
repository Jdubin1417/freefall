using Freefall.App.Shell;
using Freefall.Core.Session;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Freefall.App.Views;

/// <summary>
/// The consent step before anything leaves this PC (the Mac app's
/// disclosure): who receives the screen, text and audio — named by the brain
/// itself in session.created — what is sent, and how to stop. The yes is kept
/// per set of recipients (client-consent.json); a new recipient asks again.
/// </summary>
public sealed partial class DisclosureWindow : Window
{
    readonly AppHost _host;
    readonly ConsentRequest _request;
    bool _answered;

    internal DisclosureWindow(AppHost host, ConsentRequest request)
    {
        _host = host;
        _request = request;
        InitializeComponent();
        WindowHelper.Prepare(this, "What Freefall sends", host.Settings.Current.SeeFreefall);
        WindowHelper.Resize(this, 520, 600);
        WindowHelper.Center(this);
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p)
        {
            p.IsMaximizable = false;
            p.IsMinimizable = false;
            p.IsAlwaysOnTop = true;
        }

        if (request.ForLive)
        {
            Heading.Text = "Before Live starts";
            Subheading.Text = "Live streams your microphone and screen to its model while it is on.";
        }
        if (request.Recipients.Count == 0)
        {
            RecipientsPanel.Children.Add(new TextBlock { Text = "Only the brain on this PC: it names no hosted service." });
        }
        foreach (var name in request.Recipients)
        {
            var isNew = !request.FirstTime && request.NewOnes.Contains(name);
            RecipientsPanel.Children.Add(new TextBlock
            {
                Text = isNew ? $"• {name}  (new)" : $"• {name}",
                FontWeight = isNew ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            });
        }
        JobsText.Text = request.Line;
        var s = host.Settings.Current;
        var where = s.CaptureMode == "app" && !string.IsNullOrWhiteSpace(s.PrivateApp)
            ? $"Only the windows of {s.PrivateApp} (Private mode); everything else is blacked out, and Freefall reads and acts in that app only."
            : "Your full screen (the primary display), while a task runs or Live is on. Windows draws a yellow border around what is shared.";
        WhatText.Text = $"{where} Also the text you type or say, and the text of the app you work in. Password fields are never read.";
        if (!request.FirstTime && request.NewOnes.Count > 0)
        {
            ChangedText.Text = $"The recipients changed since you last accepted: {string.Join(", ", request.NewOnes)} {(request.NewOnes.Count == 1 ? "is" : "are")} new.";
            ChangedText.Visibility = Visibility.Visible;
        }
        // Closing the window is a no.
        Closed += (_, _) =>
        {
            if (!_answered)
            {
                _host.Session.DeclineConsent(_request);
            }
        };
    }

    void OnAccept(object sender, RoutedEventArgs e)
    {
        _answered = true;
        _host.Session.AcceptConsent(_request);
        Close();
    }

    void OnDecline(object sender, RoutedEventArgs e)
    {
        _answered = true;
        _host.Session.DeclineConsent(_request);
        Close();
    }
}
