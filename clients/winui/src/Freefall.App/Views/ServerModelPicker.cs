using Freefall.Core.Providers;
using Freefall.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Freefall.App.Views;

/// <summary>
/// The models a server the user runs offers (Ollama, LM Studio, any OpenAI-compatible
/// server), listed from the server itself so the pick is a model it really serves.
/// Shared by Settings > Models and onboarding. Picking one saves it as the model;
/// a new address loads the list again.
/// </summary>
internal sealed class ServerModelPicker : IDisposable
{
    readonly AppHost _host;
    readonly ServerModels _models = new();
    readonly ComboBox _box = new() { MinWidth = 260, PlaceholderText = "Load the server's models" };
    readonly Button _load = new() { Content = "Load models" };
    readonly TextBlock _status = new() { FontSize = 12, TextWrapping = TextWrapping.WrapWholeWords, Visibility = Visibility.Collapsed };
    readonly Grid _row = new() { ColumnSpacing = 8 };
    CancellationTokenSource? _loading;
    IReadOnlyList<ServerModel> _list = [];
    string _loadedFor = "";
    bool _syncing;
    bool _disposed;

    public ServerModelPicker(AppHost host)
    {
        _host = host;
        AutomationProperties.SetName(_box, "Models on your server");
        _row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _row.Children.Add(_box);
        Grid.SetColumn(_load, 1);
        _row.Children.Add(_load);
        Root = new StackPanel { Spacing = 4, Children = { _row, _status } };
        _load.Click += (_, _) => _ = LoadAsync();
        _box.SelectionChanged += (_, _) =>
        {
            if (_syncing || Ui.Selected(_box) is not { } id || id == _host.Settings.Current.Model.Trim())
            {
                return;
            }
            try
            {
                _host.Settings.Update(s => s.Model = id);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Say("The model was not saved: " + e.Message, "FreefallErrorBrush");
            }
        };
    }

    public StackPanel Root { get; }

    /// <summary>Show the settings: hidden for providers that are not a server the user runs;
    /// a new address (or the http choice) loads the list again.</summary>
    public void Update(AppSettings s)
    {
        var p = ProviderCatalog.ByVendor(s.Provider);
        Root.Visibility = ServerModels.Lists(p) ? Visibility.Visible : Visibility.Collapsed;
        if (Root.Visibility == Visibility.Collapsed)
        {
            return;
        }
        var target = $"{p.Vendor}|{ServerModels.BaseFor(s, p)}|{s.AllowCleartextHttp}";
        if (target != _loadedFor)
        {
            _loadedFor = target;
            _ = LoadAsync();
            return;
        }
        Show(s);
    }

    /// <summary>Ask the server again (a key was saved or removed).</summary>
    public void Reload()
    {
        _loadedFor = "";
        Update(_host.Settings.Current);
    }

    async Task LoadAsync()
    {
        if (_disposed)
        {
            return;
        }
        _loading?.Cancel();
        _loading?.Dispose();
        var cts = _loading = new CancellationTokenSource();
        var s = _host.Settings.Current;
        var p = ProviderCatalog.ByVendor(s.Provider);
        var key = p.KeyEnv is { } env ? _host.Secrets.Get(env) : null;
        _load.IsEnabled = false;
        Say("Asking the server for its models…", "TextFillColorSecondaryBrush");
        try
        {
            var result = await _models.ListAsync(ServerModels.BaseFor(s, p), key, s.AllowCleartextHttp, cts.Token);
            if (_disposed || cts.IsCancellationRequested)
            {
                return;
            }
            _list = result.Models;
            _syncing = true;
            try
            {
                Ui.Fill(_box, _list.Select(m => (m.Id, m.Label)));
            }
            finally
            {
                _syncing = false;
            }
            if (result.Problem is { } problem)
            {
                Say(problem, "FreefallErrorBrush");
                return;
            }
            Show(_host.Settings.Current);
        }
        catch (OperationCanceledException)
        {
            // A newer load or the window closing.
        }
        finally
        {
            if (!_disposed && ReferenceEquals(cts, _loading))
            {
                _load.IsEnabled = true;
            }
        }
    }

    /// <summary>Select the saved model, and say when the server does not serve it.</summary>
    void Show(AppSettings s)
    {
        if (_list.Count == 0)
        {
            return;
        }
        var p = ProviderCatalog.ByVendor(s.Provider);
        var model = string.IsNullOrWhiteSpace(s.Model) ? p.DefaultModel : s.Model.Trim();
        _syncing = true;
        try
        {
            if (_list.Any(m => m.Id == model))
            {
                Ui.Select(_box, model);
            }
            else
            {
                _box.SelectedIndex = -1;
            }
        }
        finally
        {
            _syncing = false;
        }
        var seeing = _list.Count(m => m.Vision == true);
        var count = $"{_list.Count} model{(_list.Count == 1 ? "" : "s")} on your server" + (seeing > 0 ? $", {seeing} that can see the screen" : "") + ".";
        if (!_list.Any(m => m.Id == model))
        {
            Say($"{count} It does not list \u201c{model}\u201d: pick one, or Freefall's requests will fail.", "FreefallWaitingBrush");
        }
        else if (_list.First(m => m.Id == model).Vision == false)
        {
            Say($"{count} The server says \u201c{model}\u201d can't see images, and Freefall works from screenshots: pick one that can.", "FreefallWaitingBrush");
        }
        else
        {
            Say(count, "TextFillColorSecondaryBrush");
        }
    }

    void Say(string text, string brush)
    {
        _status.Text = text;
        _status.Foreground = Ui.Res(brush);
        _status.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _loading?.Cancel();
        _loading?.Dispose();
        _models.Dispose();
    }
}
