using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Norn.App.ViewModels;
using Norn.Core.Tasks;

namespace Norn.App;

/// <summary>Functions for <c>x:Bind</c> (compiled bindings need no converters, and no reflection).</summary>
internal static class Bind
{
    /// <summary>Visible when <paramref name="text"/> has something to show.</summary>
    public static Visibility VisibleIfText(string? text) =>
        string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;

    public static bool HasText(string? text) => !string.IsNullOrWhiteSpace(text);

    public static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Visible when there is one.</summary>
    public static Visibility VisibleIfAny(object? value) => VisibleIf(value is not null);

    public static Visibility CollapsedIf(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static bool Not(bool value) => !value;

    /// <summary>The bell's accessible name: "Notifications, 2 unread".</summary>
    public static string Unread(int count) => count == 0 ? "Notifications" : $"Notifications, {count} unread";

    public static string AgentActivity(int unseen) => unseen == 0 ? "Agent activity" : $"Agent activity, {unseen} new";

    /// <summary>For a radio button bound to a number: is it this one?</summary>
    public static bool Is(int value, int expected) => value == expected;

    /// <summary><paramref name="value"/>, or <paramref name="fallback"/> when it's empty.</summary>
    public static string Or(string? value, string fallback) => string.IsNullOrEmpty(value) ? fallback : value;

    /// <summary>"List: Inbox"; empty when there's no value.</summary>
    public static string Prefix(string prefix, string? value) => string.IsNullOrEmpty(value) ? "" : prefix + value;

    // ---- How the view models' plain values look ----

    private const double IndentPerLevel = 28;

    /// <summary>A subtask's row starts further in than its parent's.</summary>
    public static Thickness Indent(int depth) => new(depth * IndentPerLevel, 0, 0, 0);

    /// <summary>Red for what needs attention (overdue, failed), or the usual caption color.</summary>
    public static Brush CriticalIf(bool critical) =>
        Resource<Brush>(critical ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");

    /// <summary>A task list's own color, or the accent color if it has none.</summary>
    public static Brush ListDot(string color) =>
        ListColor.Parse(color) is { } own ? Solid(own) : Resource<Brush>("AccentFillColorDefaultBrush");

    /// <summary>A task list's color for its name, adjusted to stay readable on this theme's background.</summary>
    public static Brush ListName(string color)
    {
        if (ListColor.Parse(color) is not { } own) return Resource<Brush>("TextFillColorSecondaryBrush");
        // Mica's base colors, near enough: text has to stand out against these.
        Rgba background = Application.Current.RequestedTheme == ApplicationTheme.Dark
            ? new Rgba(0x20, 0x20, 0x20, 0xFF)
            : new Rgba(0xF3, 0xF3, 0xF3, 0xFF);
        return Solid(ListColor.ReadableOn(own, background));
    }

    /// <summary>A task's checkbox, its ring in the priority's color: none gray, low blue, medium yellow, high red.</summary>
    public static Style PriorityCheckBox(int level) => Resource<Style>(level switch
    {
        Priority.High => "PriorityHighCheckBoxStyle",
        Priority.Medium => "PriorityMediumCheckBoxStyle",
        Priority.Low => "PriorityLowCheckBoxStyle",
        _ => "PriorityNoneCheckBoxStyle",
    });

    /// <summary>The same color, for the arrow in the task's caption.</summary>
    public static Brush PriorityColor(int level) => Resource<Brush>(level switch
    {
        Priority.High => "PriorityHighBrush",
        Priority.Medium => "PriorityMediumBrush",
        Priority.Low => "PriorityLowBrush",
        _ => "PriorityNoneBrush",
    });

    public static InfoBarSeverity Severity(NoticeSeverity severity) => severity switch
    {
        NoticeSeverity.Success => InfoBarSeverity.Success,
        NoticeSeverity.Warning => InfoBarSeverity.Warning,
        NoticeSeverity.Error => InfoBarSeverity.Error,
        _ => InfoBarSeverity.Informational,
    };

    private static SolidColorBrush Solid(Rgba color) => new(ColorHelper.FromArgb(color.A, color.R, color.G, color.B));

    private static T Resource<T>(string key) => (T)Application.Current.Resources[key];
}
