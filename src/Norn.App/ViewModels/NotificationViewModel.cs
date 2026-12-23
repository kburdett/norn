namespace Norn.App.ViewModels;

/// <summary>How serious a notice is, least first.</summary>
public enum NoticeSeverity
{
    Informational,
    Success,
    Warning,
    Error,
}

/// <summary>One notice: shown as a toast, and kept in the session's list behind the bell.</summary>
public sealed partial class NotificationViewModel(NoticeSeverity severity, string title, string message, DateTimeOffset at)
{
    public NoticeSeverity Severity { get; } = severity;

    public string Title { get; } = title;

    public string Message { get; } = message;

    public DateTimeOffset At { get; } = at;

    /// <summary>"2:15 PM", for the list behind the bell.</summary>
    public string TimeText => Phrases.Time(At);

    /// <summary>Warnings and errors stay until closed; anything else fades on its own.</summary>
    public bool StaysUntilClosed => Severity is NoticeSeverity.Warning or NoticeSeverity.Error;

    /// <summary>The list's icon: info, check, warning or error.</summary>
    public string Glyph => Severity switch
    {
        NoticeSeverity.Success => "",
        NoticeSeverity.Warning => "",
        NoticeSeverity.Error => "",
        _ => "",
    };

    public override string ToString() => $"{Title}: {Message}";
}
