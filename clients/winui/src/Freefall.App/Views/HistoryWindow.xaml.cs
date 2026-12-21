using System.Globalization;
using Freefall.App.Shell;
using Freefall.Core.History;
using Freefall.Core.Protocol;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Freefall.App.Views;

/// <summary>
/// History (the Mac app's history window): finished tasks by day with a search,
/// and for the selected one its steps with the six clocks (See, Send, Think, Act,
/// App, Check), the time spent waiting for the user, notes, the answer and any
/// problem. A task can be copied as a log or asked again in Dry-run.
/// </summary>
public sealed partial class HistoryWindow : Window
{
    static readonly Windows.UI.Color[] ClockColors =
    [
        Windows.UI.Color.FromArgb(255, 0x8A, 0x8A, 0x8A),
        Windows.UI.Color.FromArgb(255, 0xB8, 0xB8, 0xB8),
        Windows.UI.Color.FromArgb(255, 0xF2, 0x6B, 0x3A),
        Windows.UI.Color.FromArgb(255, 0xF5, 0xA8, 0x82),
        Windows.UI.Color.FromArgb(255, 0x3A, 0x8E, 0xE6),
        Windows.UI.Color.FromArgb(255, 0x9C, 0xC6, 0xF2),
    ];

    const double BarWidth = 150;

    readonly AppHost _host;
    string? _selectedId;
    bool _refreshing;
    bool _closed;

    internal HistoryWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();
        WindowHelper.Prepare(this, "Freefall History", host.Settings.Current.SeeFreefall);
        WindowHelper.Resize(this, 820, 540);
        WindowHelper.Center(this);
        host.History.Changed += OnHistoryChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            host.History.Changed -= OnHistoryChanged;
        };
        Refresh();
    }

    void OnHistoryChanged() => DispatcherQueue.TryEnqueue(Refresh);

    // ---------------------------------------------------------------- list

    void Refresh()
    {
        if (_closed)
        {
            return;
        }
        var all = _host.History.Entries;
        var term = SearchBox.Text.Trim();
        var shown = term.Length == 0 ? all : [.. all.Where(e => e.Title.Contains(term, StringComparison.CurrentCultureIgnoreCase))];
        var now = DateTimeOffset.Now;
        var groups = new List<HistoryGroup>();
        foreach (var key in (string[])["Today", "Yesterday", "Earlier"])
        {
            var group = new HistoryGroup(key);
            group.AddRange(shown.Where(e => HistoryStore.Group(e.Started, now) == key).Select(e => new HistoryRow(e, key)));
            if (group.Count > 0)
            {
                groups.Add(group);
            }
        }
        var rows = groups.SelectMany(g => g).ToList();
        var selected = rows.FirstOrDefault(r => r.Entry.Id == _selectedId) ?? rows.FirstOrDefault();
        _refreshing = true;
        TaskList.ItemsSource = new CollectionViewSource { IsSourceGrouped = true, Source = groups }.View;
        TaskList.SelectedItem = selected;
        _refreshing = false;
        _selectedId = selected?.Entry.Id;
        ListEmptyText.Text = all.Count == 0
            ? "No tasks yet. Finished tasks appear here, each step with its timings."
            : "No tasks match your search.";
        ListEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = all.Count > 0;
        ShowDetail(selected?.Entry, all.Count);
    }

    void OnSearch(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => Refresh();

    void OnSelect(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || TaskList.SelectedItem is not HistoryRow row)
        {
            return;
        }
        _selectedId = row.Entry.Id;
        ShowDetail(row.Entry, _host.History.Entries.Count);
    }

    // ---------------------------------------------------------------- detail

    void ShowDetail(HistoryEntry? e, int total)
    {
        Detail.Children.Clear();
        if (e is null)
        {
            NoneText.Text = total == 0 ? "No tasks yet" : "No tasks match your search";
            NoneText.Visibility = Visibility.Visible;
            return;
        }
        NoneText.Visibility = Visibility.Collapsed;

        var header = new StackPanel { Spacing = 4 };
        header.Children.Add(new TextBlock
        {
            Text = e.Title,
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            TextWrapping = TextWrapping.WrapWholeWords,
            IsTextSelectionEnabled = true,
        });
        header.Children.Add(Ui.Hint(Meta(e)));
        Detail.Children.Add(header);
        Detail.Children.Add(Buttons(e));

        if (e.Problem is { Length: > 0 } problem)
        {
            Detail.Children.Add(new InfoBar { Title = "Problem", Message = problem, Severity = InfoBarSeverity.Error, IsOpen = true, IsClosable = false });
        }
        if (e.Notes.Count > 0)
        {
            Detail.Children.Add(Card("Notes", string.Join(" ", e.Notes)));
        }
        if (e.Answer is { Length: > 0 } answer)
        {
            Detail.Children.Add(Card("Answer", answer));
        }

        Detail.Children.Add(new TextBlock { Text = "Actions", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        if (e.Steps.Count == 0)
        {
            Detail.Children.Add(Ui.Hint("No actions: it answered, or stopped, before acting."));
            return;
        }
        Detail.Children.Add(Legend());
        var scale = Math.Max(1, e.Steps.Max(s => s.Timings.Sum(v => v ?? 0)));
        var list = new StackPanel { Spacing = 0 };
        for (var i = 0; i < e.Steps.Count; i++)
        {
            if (i > 0)
            {
                list.Children.Add(new Rectangle { Height = 1, Fill = Ui.Res("DividerStrokeColorDefaultBrush"), Margin = new Thickness(0, 6, 0, 6) });
            }
            list.Children.Add(StepRow(i + 1, e.Steps[i], scale));
        }
        Detail.Children.Add(list);
    }

    static string Meta(HistoryEntry e)
    {
        var culture = CultureInfo.CurrentCulture;
        var started = e.Started.ToLocalTime();
        var group = HistoryStore.Group(e.Started, DateTimeOffset.Now);
        var day = group == "Earlier" ? started.ToString("MMM d", culture) : group;
        var actions = e.Steps.Count == 1 ? "1 action" : $"{e.Steps.Count} actions";
        var text = $"{day} {started.ToString("t", culture)} · {ModeName(e.Mode)} · {StateName(e.State)} · {actions} · {Ui.Duration(e.Duration)}";
        if (e.ConfirmWaitSeconds > 0)
        {
            text += $", {e.ConfirmWaitSeconds.ToString("0.0", culture)} s of it waiting for you";
        }
        return text;
    }

    static string ModeName(string mode) => mode switch
    {
        "background" => "Background",
        "guide" => "Guide",
        "drive" => "Drive",
        _ => "Dry-run",
    };

    static string StateName(string state) => state switch
    {
        "done" => "Done",
        "stopped" => "Stopped",
        _ => state.Length > 0 ? char.ToUpperInvariant(state[0]) + state[1..] : "Ended",
    };

    StackPanel Buttons(HistoryEntry e)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var replay = new Button { Content = "Replay in Dry-run", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        ToolTipService.SetToolTip(replay, "Asks again in Dry-run: Freefall shows what it would do and clicks nothing. Replays are not recorded.");
        replay.IsEnabled = (e.Request.Trim().Length > 0 ? e.Request : e.Title).Trim().Length > 0;
        replay.Click += (_, _) => Replay(e);
        var copy = new Button { Content = "Copy log" };
        ToolTipService.SetToolTip(copy, "Copies the steps, their timings, notes, answer and problem as text.");
        var copied = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = Ui.Res("TextFillColorSecondaryBrush") };
        copy.Click += (_, _) =>
        {
            try
            {
                CommandWindow.CopyText(HistoryStore.Log(e));
                copied.Text = "Copied";
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                copied.Text = "Could not copy. Try again.";
            }
        };
        row.Children.Add(replay);
        row.Children.Add(copy);
        row.Children.Add(copied);
        return row;
    }

    static Border Card(string title, string text)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = Ui.Res("TextFillColorSecondaryBrush"),
        });
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        return new Border { Style = (Style)Application.Current.Resources["CardBorder"], Child = panel };
    }

    static StackPanel Legend()
    {
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        AutomationProperties.SetAccessibilityView(legend, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        for (var i = 0; i < HistoryStore.TimingNames.Length; i++)
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            item.Children.Add(new Rectangle
            {
                Width = 8,
                Height = 8,
                RadiusX = 2,
                RadiusY = 2,
                Fill = new SolidColorBrush(ClockColors[i]),
                VerticalAlignment = VerticalAlignment.Center,
            });
            item.Children.Add(new TextBlock { Text = HistoryStore.TimingNames[i], FontSize = 12, Foreground = Ui.Res("TextFillColorSecondaryBrush") });
            legend.Children.Add(item);
        }
        return legend;
    }

    static Grid StepRow(int n, HistoryStep s, double scale)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(BarWidth) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });

        var mono = new FontFamily("Consolas");
        var number = new TextBlock { Text = n.ToString(CultureInfo.CurrentCulture), FontFamily = mono, Foreground = Ui.Res("TextFillColorTertiaryBrush") };
        row.Children.Add(number);

        var words = StepWords.For(s.Line);
        var text = new StackPanel { Spacing = 1 };
        text.Children.Add(new TextBlock { Text = words, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock
        {
            Text = s.Line,
            FontFamily = mono,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Ui.Res("TextFillColorTertiaryBrush"),
        });
        if (s.Error is { Length: > 0 } error)
        {
            text.Children.Add(new TextBlock { Text = error, FontSize = 12, TextWrapping = TextWrapping.WrapWholeWords, Foreground = Ui.Res("FreefallErrorBrush") });
        }
        var timings = Timings(s);
        if (timings.Length > 0)
        {
            text.Children.Add(new TextBlock { Text = timings, FontSize = 11, TextWrapping = TextWrapping.WrapWholeWords, Foreground = Ui.Res("TextFillColorSecondaryBrush") });
        }
        ToolTipService.SetToolTip(text, s.Error is null ? s.Line : $"{s.Line}\n{s.Error}");
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        var mark = new FontIcon
        {
            Glyph = s.Ok ? "\uE73E" : "\uE711",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 0, 0),
            Foreground = Ui.Res(s.Ok ? "FreefallOkBrush" : "FreefallErrorBrush"),
        };
        Grid.SetColumn(mark, 2);
        row.Children.Add(mark);

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, Height = 10, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 0, 0) };
        for (var i = 0; i < s.Timings.Length && i < ClockColors.Length; i++)
        {
            if (s.Timings[i] is { } ms && ms > 0)
            {
                bar.Children.Add(new Rectangle
                {
                    Width = Math.Max(1.5, ms / scale * (BarWidth - 6)),
                    RadiusX = 2,
                    RadiusY = 2,
                    Fill = new SolidColorBrush(ClockColors[i]),
                });
            }
        }
        Grid.SetColumn(bar, 3);
        row.Children.Add(bar);

        var totalMs = s.Timings.Sum(v => v ?? 0);
        var total = new TextBlock
        {
            Text = totalMs > 0 ? Ui.Seconds(totalMs) : "",
            FontFamily = mono,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = Ui.Res("TextFillColorPrimaryBrush"),
        };
        Grid.SetColumn(total, 4);
        row.Children.Add(total);

        AutomationProperties.SetName(row, $"Action {n}, {words}, {(s.Ok ? "done" : "failed")}{(totalMs > 0 ? ", " + Ui.Seconds(totalMs) : "")}. {timings}");
        return row;
    }

    /// <summary>"See 0.12 s · Think 1.4 s · Act 0.31 s": the clocks the step has.</summary>
    static string Timings(HistoryStep s) =>
        string.Join(" · ", s.Timings
            .Select((v, i) => v is { } ms && i < HistoryStore.TimingNames.Length ? $"{HistoryStore.TimingNames[i]} {Ui.Seconds(ms)}" : null)
            .OfType<string>());

    // ---------------------------------------------------------------- actions

    void Replay(HistoryEntry e)
    {
        var request = e.Request.Trim().Length > 0 ? e.Request : e.Title;
        try
        {
            if (_host.Settings.Current.Mode != "dry-run")
            {
                _host.Settings.Update(s => s.Mode = "dry-run");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorBar.Title = "Not replayed";
            ErrorBar.Message = "Freefall could not switch to Dry-run: " + ex.Message;
            ErrorBar.IsOpen = true;
            return;
        }
        _host.Session.Submit(request, replay: true);
        _host.ShowCommandBox(nearTray: false);
    }

    async void OnClear(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await Ui.ConfirmAsync(Content.XamlRoot, "Clear history?",
                    "Every finished task in History is deleted from this PC. This cannot be undone.", "Clear history"))
            {
                _host.History.Clear();
            }
        }
        catch (Exception ex)
        {
            ErrorBar.Title = "History was not cleared";
            ErrorBar.Message = ex.Message;
            ErrorBar.IsOpen = true;
        }
    }
}

/// <summary>A task in the History list.</summary>
public sealed class HistoryRow
{
    internal HistoryRow(HistoryEntry entry, string group)
    {
        Entry = entry;
        var culture = CultureInfo.CurrentCulture;
        var started = entry.Started.ToLocalTime();
        Time = group == "Earlier" ? $"{started.ToString("MMM d", culture)}, {started.ToString("t", culture)}" : started.ToString("t", culture);
        Length = Ui.Duration(entry.Duration);
        var failed = entry.Problem is { Length: > 0 } || entry.Steps.Any(s => !s.Ok);
        (Glyph, GlyphBrush, var state) = (entry.State, failed) switch
        {
            ("done", false) => ("\uE73E", Ui.Res("FreefallOkBrush"), "done"),
            (_, true) => ("\uE783", Ui.Res("FreefallErrorBrush"), "had a problem"),
            _ => ("\uE71A", (Brush)new SolidColorBrush(Colors.Gray), "stopped"),
        };
        Spoken = $"{entry.Title}, {state}, {Time}, {Length}";
    }

    public HistoryEntry Entry { get; }

    public string Title => Entry.Title;

    public string Time { get; }

    public string Length { get; }

    public string Glyph { get; }

    public Brush GlyphBrush { get; }

    public string Spoken { get; }
}

/// <summary>Today, Yesterday or Earlier, with their tasks.</summary>
public sealed class HistoryGroup(string key) : List<HistoryRow>
{
    public string Key { get; } = key;
}
