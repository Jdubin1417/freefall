using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Freefall.App.Views;

/// <summary>Small view helpers the Settings, History, Onboarding and update windows share.</summary>
internal static class Ui
{
    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>A secondary line of explanation under a setting.</summary>
    public static TextBlock Hint(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.WrapWholeWords,
        FontSize = 12,
        Foreground = Res("TextFillColorSecondaryBrush"),
    };

    /// <summary>Milliseconds as seconds: two decimals under a second, one above.</summary>
    public static string Seconds(double ms) =>
        (ms < 1000 ? (ms / 1000).ToString("0.00", CultureInfo.CurrentCulture) : (ms / 1000).ToString("0.0", CultureInfo.CurrentCulture)) + " s";

    /// <summary>A task's length: "4.2 s", or "2:05" from a minute on.</summary>
    public static string Duration(TimeSpan d) =>
        d.TotalSeconds < 60
            ? Math.Max(0, d.TotalSeconds).ToString("0.0", CultureInfo.CurrentCulture) + " s"
            : $"{(int)d.TotalMinutes}:{d.Seconds:00}";

    /// <summary>Opens a web page or a Windows Settings page.</summary>
    public static async Task OpenAsync(Uri uri) => await Windows.System.Launcher.LaunchUriAsync(uri);

    /// <summary>Asks a question in a dialog over <paramref name="root"/>'s window; true for <paramref name="yes"/>.</summary>
    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, object content, string yes, string no = "Cancel")
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            Title = title,
            Content = content is string text ? new TextBlock { Text = text, TextWrapping = TextWrapping.WrapWholeWords } : content,
            PrimaryButtonText = yes,
            CloseButtonText = no,
            DefaultButton = ContentDialogButton.Close,
        };
        if (root.Content is FrameworkElement fe)
        {
            dialog.RequestedTheme = fe.ActualTheme;
        }
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>Fills a combo box with (value, label) choices; an unknown saved value is kept as its own item.</summary>
    public static void Fill(ComboBox box, IEnumerable<(string Value, string Label)> choices)
    {
        box.Items.Clear();
        foreach (var (value, label) in choices)
        {
            box.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        }
    }

    /// <summary>Selects the item whose tag is <paramref name="value"/>, adding it when it is not offered.</summary>
    public static void Select(ComboBox box, string value)
    {
        var item = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag as string, value, StringComparison.Ordinal));
        if (item is null)
        {
            item = new ComboBoxItem { Content = value, Tag = value };
            box.Items.Add(item);
        }
        if (!ReferenceEquals(box.SelectedItem, item))
        {
            box.SelectedItem = item;
        }
    }

    /// <summary>The selected item's tag, or null.</summary>
    public static string? Selected(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    /// <summary>Opens or closes an info bar; a closed one takes no room (nor a panel's spacing).</summary>
    public static void Open(InfoBar bar, bool open)
    {
        bar.IsOpen = open;
        bar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }
}
