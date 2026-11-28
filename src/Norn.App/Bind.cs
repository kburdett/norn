using Microsoft.UI.Xaml;

namespace Norn.App;

/// <summary>Functions for <c>x:Bind</c> (compiled bindings need no converters, and no reflection).</summary>
internal static class Bind
{
    /// <summary>Visible when <paramref name="text"/> has something to show.</summary>
    public static Visibility VisibleIfText(string? text) =>
        string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
}
