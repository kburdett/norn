using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Norn.App;

/// <summary>A question to answer before something goes ahead. Cancelling is the default, so Enter alone changes nothing.</summary>
internal static class ConfirmDialog
{
    /// <summary>Asks, and waits for the answer.</summary>
    /// <param name="root">Where to show it: the page's or window's XamlRoot.</param>
    /// <param name="action">What the button that goes ahead says, such as "Delete".</param>
    public static async Task<bool> AskAsync(XamlRoot root, string title, string message, string action) =>
        await Create(root, title, Text(message), action).ShowAsync() == ContentDialogResult.Primary;

    /// <summary>The dialog itself, for a question that needs more than <see cref="AskAsync"/>.</summary>
    public static ContentDialog Create(XamlRoot root, string title, UIElement content, string action, string cancel = "Cancel") => new()
    {
        XamlRoot = root,
        Title = title,
        Content = content,
        PrimaryButtonText = action,
        CloseButtonText = cancel,
        DefaultButton = ContentDialogButton.Close,
    };

    /// <summary>Text that wraps.</summary>
    public static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
}
