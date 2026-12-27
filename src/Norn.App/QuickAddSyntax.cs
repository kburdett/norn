using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace Norn.App;

/// <summary>
/// Quick add's syntax help (design: "Quick add syntax"), for quick add and the box for a new subtask:
/// one row per kind of token, its examples in a monospace font, and a short note where they need one.
/// </summary>
internal static class QuickAddSyntax
{
    private const string List = "List";

    private static readonly (string Kind, string[] Examples, string? Note)[] s_tokens =
    [
        ("Due", ["today", "tmr", "fri", "next week", "in 3 days", "dec 5", "2026-12-05"], null),
        ("Time", ["5pm", "5:30pm", "at 17:00"], "after a date; alone, it's today"),
        ("Repeat", ["daily", "every 3 days", "every mon, wed", "every weekday"], null),
        (List, ["#Homelab"], null),
        ("Category", ["%Errands"], null),
        ("Priority", ["p1", "p2", "p3", "p4"], "none, low, medium, high"),
        ("Start", ["{mon}", "{dec 10}"], null),
        ("Reminder", ["!", "!30m", "!2h", "!1d", "!5pm"], "at the due time, that long before, or at a time"),
    ];

    /// <summary>Fills in the help, the first time it's shown.</summary>
    /// <param name="forSubtask">Without #List: a subtask goes in its parent's.</param>
    public static void Fill(Grid help, bool forSubtask = false)
    {
        if (help.Children.Count > 0) return;
        help.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        help.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Brush secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        FontFamily mono = new("Cascadia Mono, Consolas");
        Style caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        int row = 0;
        void Add(string kind, TextBlock content)
        {
            help.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            TextBlock label = new() { Text = kind, Style = caption, Foreground = secondary };
            Grid.SetRow(label, row);
            Grid.SetRow(content, row);
            Grid.SetColumn(content, 1);
            help.Children.Add(label);
            help.Children.Add(content);
            row++;
        }
        foreach ((string kind, string[] examples, string? note) in s_tokens)
        {
            if (forSubtask && kind == List) continue;
            TextBlock text = new() { Style = caption, TextWrapping = TextWrapping.Wrap };
            for (int i = 0; i < examples.Length; i++)
            {
                if (i > 0) text.Inlines.Add(new Run { Text = "  ·  ", Foreground = secondary });
                text.Inlines.Add(new Run { Text = examples[i], FontFamily = mono });
            }
            if (note is not null) text.Inlines.Add(new Run { Text = $"     {note}", Foreground = secondary });
            // Read as one line by screen readers: "Due: today, tmr, …".
            AutomationProperties.SetName(text,
                $"{kind}: {string.Join(", ", examples)}{(note is null ? "" : $"; {note}")}");
            Add(kind, text);
        }
        Add("Text", new TextBlock
        {
            Style = caption,
            Foreground = secondary,
            TextWrapping = TextWrapping.Wrap,
            Text = "Only the first date counts. Put words in \"quotes\" to keep them in the title.",
        });
    }
}
