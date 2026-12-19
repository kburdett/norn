using Microsoft.UI.Xaml;

namespace Norn.App;

/// <summary>Functions for <c>x:Bind</c> (compiled bindings need no converters, and no reflection).</summary>
internal static class Bind
{
    /// <summary>Visible when <paramref name="text"/> has something to show.</summary>
    public static Visibility VisibleIfText(string? text) =>
        string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility CollapsedIf(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static bool Not(bool value) => !value;

    public static bool Both(bool a, bool b) => a && b;

    /// <summary>The bell's accessible name: "Notifications, 2 unread".</summary>
    public static string Unread(int count) => count == 0 ? "Notifications" : $"Notifications, {count} unread";

    public static string AgentActivity(int unseen) => unseen == 0 ? "Agent activity" : $"Agent activity, {unseen} new";

    /// <summary>For a radio button bound to a number: is it this one?</summary>
    public static bool Is(int value, int expected) => value == expected;

    /// <summary><paramref name="value"/>, or <paramref name="fallback"/> when it's empty.</summary>
    public static string Or(string? value, string fallback) => string.IsNullOrEmpty(value) ? fallback : value;

    /// <summary>"List: Inbox"; empty when there's no value.</summary>
    public static string Prefix(string prefix, string? value) => string.IsNullOrEmpty(value) ? "" : prefix + value;
}
