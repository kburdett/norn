using System.Globalization;
using Microsoft.UI.Xaml.Controls;

namespace Norn.App.ViewModels;

/// <summary>One notice: shown as a toast, and kept in the session's list behind the bell.</summary>
public sealed partial class NotificationViewModel(InfoBarSeverity severity, string title, string message, DateTimeOffset at)
{
    public InfoBarSeverity Severity { get; } = severity;

    public string Title { get; } = title;

    public string Message { get; } = message;

    public DateTimeOffset At { get; } = at;

    /// <summary>"2:15 PM", for the list behind the bell.</summary>
    public string TimeText => At.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

    /// <summary>Warnings and errors stay until closed; anything else fades on its own.</summary>
    public bool StaysUntilClosed => Severity is InfoBarSeverity.Warning or InfoBarSeverity.Error;

    /// <summary>The list's icon: info, check, warning or error.</summary>
    public string Glyph => Severity switch
    {
        InfoBarSeverity.Success => "",
        InfoBarSeverity.Warning => "",
        InfoBarSeverity.Error => "",
        _ => "",
    };

    public override string ToString() => $"{Title}: {Message}";
}
