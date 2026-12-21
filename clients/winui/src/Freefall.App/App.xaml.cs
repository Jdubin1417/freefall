using Microsoft.UI.Xaml;

namespace Freefall.App;

public partial class App : Application
{
    readonly string[] _args;
    AppHost? _host;

    public App(string[] args)
    {
        _args = args;
        Current = this;
        InitializeComponent();
        // A tray app lives on with no window open; Quit ends it.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, e) =>
        {
            _host?.LogCrash(e.Exception);
            e.Handled = true;
        };
    }

    public static new App? Current { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // --data DIR: settings, history, logs and consent in DIR (tests and demos).
        var data = Array.IndexOf(_args, "--data");
        if (data >= 0 && data + 1 < _args.Length)
        {
            var dir = Path.GetFullPath(_args[data + 1]);
            Core.Settings.AppPaths.LocalData = dir;
            Core.Settings.AppPaths.UserData = Path.Combine(dir, "user");
        }
        _host = new AppHost(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
        _host.Start(background: _args.Contains("--background", StringComparer.OrdinalIgnoreCase),
            fake: _args.Contains("--fake", StringComparer.OrdinalIgnoreCase));
        // --show settings[:page]|history|updates[:check]|onboarding: open a window at start (tests, shortcuts).
        var show = Array.IndexOf(_args, "--show");
        if (show >= 0 && show + 1 < _args.Length)
        {
            Show(_host, _args[show + 1]);
        }
    }

    static void Show(AppHost host, string what)
    {
        var parts = what.Split(':', 2, StringSplitOptions.TrimEntries);
        var detail = parts.Length > 1 ? parts[1] : null;
        switch (parts[0].ToLowerInvariant())
        {
            case "settings":
                host.ShowSettings(detail);
                break;
            case "history":
                host.ShowHistory();
                break;
            case "updates":
                host.ShowUpdates(checkNow: string.Equals(detail, "check", StringComparison.OrdinalIgnoreCase));
                break;
            case "onboarding":
                host.ShowOnboarding();
                break;
        }
    }

    /// <summary>Freefall was started again: show the running one.</summary>
    internal void OnSecondLaunch() => _host?.Queue.TryEnqueue(() => _host.ShowCommandBox(nearTray: false));
}
