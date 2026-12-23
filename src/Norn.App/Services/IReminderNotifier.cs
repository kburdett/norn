namespace Norn.App.Services;

/// <summary>
/// What a click on a reminder notification asks for. Notifications already on screen carry these
/// strings, and can outlive the Norn that showed them: they mustn't change.
/// </summary>
internal static class ReminderActions
{
    public const string Open = "open";
    public const string Complete = "complete";
    public const string Snooze = "snooze";
    public const string Dismiss = "dismiss";

    /// <summary>The grouped notification's.</summary>
    public const string Today = "today";

    /// <summary>The update notification's: its body opens Settings at About, and its button installs the update too.</summary>
    public const string ShowUpdate = "update";
    public const string InstallUpdate = "installUpdate";
}

/// <summary>What the user did with a reminder notification.</summary>
/// <param name="Action">One of <see cref="ReminderActions"/>.</param>
/// <param name="Uid">The task, for the actions on one.</param>
/// <param name="SnoozeMinutes">For <see cref="ReminderActions.Snooze"/>: the choice in the notification's box.</param>
public sealed record ReminderAction(string Action, string? Uid, int SnoozeMinutes);

/// <summary>One reminder to show.</summary>
/// <param name="Detail">"Due today, 5:00 PM · Errands".</param>
public sealed record ReminderNotice(string Uid, string Title, string Detail);

/// <summary>Where <see cref="ReminderService"/> shows reminders: Windows' notifications (<c>ReminderNotifier</c>).</summary>
public interface IReminderNotifier
{
    void Show(ReminderNotice notice);

    /// <summary>Many reminders at once (missed while Norn was closed), as one notification.</summary>
    void ShowGroup(IReadOnlyList<ReminderNotice> notices);

    /// <summary>Takes away reminders whose task isn't one of <paramref name="openUids"/>.</summary>
    Task RemoveStaleAsync(IReadOnlySet<string> openUids);
}
