using System.Globalization;
using Freefall.App.Shell;
using Freefall.Core.Updates;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace Freefall.App.Views;

/// <summary>
/// "Check for updates" (the Mac app's update sheet): asks GitHub through the brain
/// for a newer signed release, downloads it only after the user says so, proves the
/// installer again (size, SHA-256, Authenticode publisher), and installs it only
/// when no task runs. Installing closes Freefall.
/// </summary>
public sealed partial class UpdateWindow : Window
{
    enum Stage
    {
        Idle,
        Checking,
        Told,
        Offered,
        Downloading,
        Verifying,
        Ready,
    }

    readonly AppHost _host;
    CancellationTokenSource? _work;
    Stage _stage;
    UpdateOutcome? _offer;
    InstallerCheck? _ready;
    Uri? _link;
    bool _closed;

    internal UpdateWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();
        WindowHelper.Prepare(this, "Freefall updates", host.Settings.Current.SeeFreefall);
        WindowHelper.Resize(this, 460, 300);
        WindowHelper.Center(this);
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.IsMaximizable = false;
            p.IsMinimizable = false;
        }
        VersionText.Text = $"You have Freefall {host.Updates.CurrentVersion}.";
        host.Session.StateChanged += RefreshBlocked;
        Closed += (_, _) =>
        {
            _closed = true;
            host.Session.StateChanged -= RefreshBlocked;
            _work?.Cancel();
            _ready?.Dispose();
            _ready = null;
        };
        Show(Stage.Idle, "Freefall asks GitHub for a newer signed release. Nothing downloads without your OK.");
    }

    /// <summary>Shows the window; <paramref name="checkNow"/> starts a check unless one is under way or an update waits.</summary>
    internal void ShowWindow(bool checkNow)
    {
        WindowHelper.Show(this);
        if (checkNow && _stage is Stage.Idle or Stage.Told)
        {
            _ = CheckAsync();
        }
    }

    // ---------------------------------------------------------------- steps

    async Task CheckAsync()
    {
        var cts = Begin(Stage.Checking, "Asking GitHub for a newer signed release…");
        UpdateOutcome outcome;
        try
        {
            outcome = await _host.Updates.CheckAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            if (!_closed)
            {
                Show(Stage.Idle, "The check was stopped.");
            }
            return;
        }
        catch (Exception e)
        {
            if (!_closed)
            {
                Tell("The update check failed: " + e.Message, problem: true, null);
            }
            return;
        }
        finally
        {
            Finish(cts);
        }
        if (_closed)
        {
            return;
        }
        var next = UpdateService.Next(outcome, UpdateTrigger.User, _host.UpdateState.Current.SkippedVersion);
        switch (next.Kind)
        {
            case UpdateNextKind.AskToDownload:
                Offer(outcome, null);
                break;
            case UpdateNextKind.AskToInstall when outcome.Info is { } info:
                await VerifyAsync(info, outcome.ReleasesUrl);
                break;
            default:
                Tell(next.Message ?? outcome.Message, problem: outcome.Status is not UpdateStatus.UpToDate, outcome.ReleasesUrl);
                break;
        }
    }

    void Offer(UpdateOutcome outcome, string? note)
    {
        _offer = outcome;
        var info = outcome.Info;
        _link = info?.NotesUrl ?? info?.ReleasesUrl ?? outcome.ReleasesUrl ?? UpdateService.ReleasesPage;
        NotesLink.Content = info?.NotesUrl is not null ? "Read the release notes" : "View releases";
        Heading.Text = "An update is available";
        var text = outcome.Message;
        if (info?.Published is { Length: > 0 } published)
        {
            text += $" Published {published}.";
        }
        if (info is not null && info.Version == _host.UpdateState.Current.SkippedVersion)
        {
            text += " You chose to skip this version before.";
        }
        Show(Stage.Offered, note is null ? text : $"{note} {text}");
    }

    async Task DownloadAsync()
    {
        var version = _offer?.Info?.Version ?? "";
        var cts = Begin(Stage.Downloading, $"Downloading Freefall {version}…");
        var progress = new Progress<double>(v =>
        {
            if (_stage == Stage.Downloading)
            {
                DownloadProgress.IsIndeterminate = false;
                DownloadProgress.Value = v;
                MessageText.Text = $"Downloading Freefall {version}… {v.ToString("P0", CultureInfo.CurrentCulture)}";
            }
        });
        UpdateOutcome done;
        try
        {
            done = await _host.Updates.DownloadAsync(progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            if (!_closed && _offer is not null)
            {
                Offer(_offer, "The download was stopped; nothing was kept.");
            }
            return;
        }
        catch (Exception e)
        {
            if (!_closed)
            {
                Tell("The download failed: " + e.Message, problem: true, _offer?.ReleasesUrl);
            }
            return;
        }
        finally
        {
            Finish(cts);
        }
        if (_closed)
        {
            return;
        }
        var next = UpdateService.Next(done, UpdateTrigger.User);
        if (next.Kind == UpdateNextKind.AskToInstall && done.Info is { } info)
        {
            await VerifyAsync(info, done.ReleasesUrl);
        }
        else
        {
            Tell(next.Message ?? done.Message, problem: true, done.ReleasesUrl);
        }
    }

    async Task VerifyAsync(UpdateInfo info, Uri? releases)
    {
        var cts = Begin(Stage.Verifying, "Checking the installer: its size, its SHA-256 and who signed it…");
        InstallerCheck check;
        try
        {
            check = await _host.Updates.VerifyInstallerAsync(info, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            if (!_closed)
            {
                Tell("The installer could not be checked: " + e.Message, problem: true, releases);
            }
            return;
        }
        finally
        {
            Finish(cts);
        }
        if (_closed || !check.Ok)
        {
            check.Dispose();
            if (!_closed)
            {
                Tell(check.Message, problem: true, releases ?? info.ReleasesUrl);
            }
            return;
        }
        _ready = check;
        _link = info.NotesUrl;
        NotesLink.Content = "Read the release notes";
        Heading.Text = "Ready to install";
        Show(Stage.Ready, check.Message);
        RefreshBlocked();
    }

    void Install()
    {
        if (_ready is not { } check)
        {
            return;
        }
        if (UpdateService.InstallBlocked(_host.Session.CurrentTask is { Running: true }) is not null)
        {
            RefreshBlocked();
            return;
        }
        _ready = null;
        try
        {
            _host.Updates.Install(check);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            check.Dispose();
            Tell("Windows Installer did not start: " + e.Message + " Get the installer from the releases page.", problem: true, check.Info?.ReleasesUrl);
            return;
        }
        // Windows Installer replaces the app: Freefall closes now.
        _host.Quit();
    }

    // ---------------------------------------------------------------- view

    CancellationTokenSource Begin(Stage stage, string message)
    {
        var cts = new CancellationTokenSource();
        _work = cts;
        Show(stage, message);
        return cts;
    }

    void Finish(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_work, cts))
        {
            _work = null;
        }
        cts.Dispose();
    }

    void Tell(string message, bool problem, Uri? releases)
    {
        _link = problem ? releases ?? UpdateService.ReleasesPage : null;
        NotesLink.Content = "View releases";
        Heading.Text = problem ? "Freefall could not update" : "Freefall updates";
        Show(Stage.Told, message);
    }

    void Show(Stage stage, string message)
    {
        _stage = stage;
        MessageText.Text = message;
        if (stage is Stage.Idle or Stage.Checking)
        {
            Heading.Text = "Freefall updates";
        }
        var spinning = stage is Stage.Checking or Stage.Verifying;
        Busy.IsActive = spinning;
        Busy.Visibility = spinning ? Visibility.Visible : Visibility.Collapsed;
        DownloadProgress.Visibility = stage == Stage.Downloading ? Visibility.Visible : Visibility.Collapsed;
        if (stage == Stage.Downloading)
        {
            DownloadProgress.IsIndeterminate = true;
            DownloadProgress.Value = 0;
        }
        SkipButton.Visibility = stage == Stage.Offered ? Visibility.Visible : Visibility.Collapsed;
        NotesLink.Visibility = _link is not null && stage is Stage.Offered or Stage.Told or Stage.Ready ? Visibility.Visible : Visibility.Collapsed;
        Ui.Open(BlockedBar, false);
        PrimaryButton.Content = stage switch
        {
            Stage.Offered => "Download",
            Stage.Ready => "Install",
            _ => "Check now",
        };
        PrimaryButton.IsEnabled = true;
        PrimaryButton.Visibility = stage is Stage.Checking or Stage.Downloading or Stage.Verifying ? Visibility.Collapsed : Visibility.Visible;
        SecondaryButton.Content = stage switch
        {
            Stage.Checking or Stage.Downloading => "Cancel",
            Stage.Offered or Stage.Ready => "Later",
            _ => "Close",
        };
        SecondaryButton.IsEnabled = stage != Stage.Verifying;
    }

    void RefreshBlocked()
    {
        if (_stage != Stage.Ready)
        {
            return;
        }
        var why = UpdateService.InstallBlocked(_host.Session.CurrentTask is { Running: true });
        BlockedBar.Message = why ?? "";
        Ui.Open(BlockedBar, why is not null);
        PrimaryButton.IsEnabled = why is null;
    }

    // ---------------------------------------------------------------- input

    void OnPrimary(object sender, RoutedEventArgs e)
    {
        switch (_stage)
        {
            case Stage.Offered:
                _ = DownloadAsync();
                break;
            case Stage.Ready:
                Install();
                break;
            case Stage.Idle or Stage.Told:
                _ = CheckAsync();
                break;
        }
    }

    void OnSecondary(object sender, RoutedEventArgs e)
    {
        if (_stage is Stage.Checking or Stage.Downloading)
        {
            _work?.Cancel();
        }
        else
        {
            Close();
        }
    }

    void OnSkip(object sender, RoutedEventArgs e)
    {
        if (_offer?.Info?.Version is { } version)
        {
            _host.UpdateState.Update(s => s.SkippedVersion = version);
        }
        Close();
    }

    void OnNotes(object sender, RoutedEventArgs e)
    {
        if (_link is { } link)
        {
            _ = Ui.OpenAsync(link);
        }
    }
}
