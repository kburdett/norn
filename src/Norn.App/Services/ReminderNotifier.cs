using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Norn.App.Services;

/// <summary>
/// Reminder notifications (design: "Reminders"), through Windows App SDK app notifications. They
/// work without package identity: an unpackaged app registers its own activator. Each shows the
/// task with Complete, Snooze (with a choice of how long) and Dismiss, in the Reminder scenario so
/// it stays on screen until acted on. Clicking the body opens the task. The update notification
/// (design: "Updating") goes through here too, as a process registers for notifications only once.
/// </summary>
public sealed partial class ReminderNotifier : IReminderNotifier, IDisposable
{
    public const int DefaultSnoozeMinutes = 15;

    // Also carried by notifications already on screen, like ReminderActions.
    private const string ActionArgument = "action";
    private const string UidArgument = "uid";
    private const string SnoozeInput = "snooze";
    private const string Group = "reminders";
    private const string MissedTag = "missed";
    private const string UpdatesGroup = "updates";
    private const string UpdateTag = "update";

    private readonly AppNotificationManager _manager = AppNotificationManager.Default;
    private bool _registered;

    /// <summary>Raised (on a background thread) when a notification or one of its buttons is clicked.</summary>
    public event EventHandler<ReminderAction>? Invoked;

    /// <summary>Registers for notifications; false (logged) if Windows refused, in which case reminders aren't shown.</summary>
    public bool Register()
    {
        try
        {
            _manager.NotificationInvoked += OnInvoked;
            _manager.Register();
            _registered = true;
        }
        catch (COMException ex)
        {
            AppLog.For("Norn.Reminders").NotificationsUnavailable(ex.Message);
        }
        return _registered;
    }

    /// <summary>The action a launch by notification carries (Norn wasn't running when it was clicked).</summary>
    public static ReminderAction? FromLaunch()
    {
        AppActivationArguments activated = AppInstance.GetCurrent().GetActivatedEventArgs();
        return activated.Kind == ExtendedActivationKind.AppNotification
            && activated.Data is AppNotificationActivatedEventArgs args
            ? Parse(args)
            : null;
    }

    public void Show(ReminderNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        if (!_registered) return;
        AppNotificationComboBox snooze = new AppNotificationComboBox(SnoozeInput)
            .AddItem("5", "5 minutes")
            .AddItem("15", "15 minutes")
            .AddItem("60", "1 hour")
            .AddItem("1440", "1 day")
            .SetSelectedItem(DefaultSnoozeMinutes.ToString(CultureInfo.InvariantCulture));
        Send(Tag(notice.Uid), Group, () => new AppNotificationBuilder()
            .SetScenario(AppNotificationScenario.Reminder)
            .AddArgument(ActionArgument, ReminderActions.Open).AddArgument(UidArgument, notice.Uid)
            .AddText(notice.Title)
            .AddText(notice.Detail)
            .AddComboBox(snooze)
            .AddButton(Button("Complete").AddArgument(ActionArgument, ReminderActions.Complete).AddArgument(UidArgument, notice.Uid))
            .AddButton(Button("Snooze").AddArgument(ActionArgument, ReminderActions.Snooze).AddArgument(UidArgument, notice.Uid))
            .AddButton(Button("Dismiss").AddArgument(ActionArgument, ReminderActions.Dismiss).AddArgument(UidArgument, notice.Uid))
            .BuildNotification());
    }

    /// <summary>Many reminders at once (missed while Norn was closed): one notification that opens Today.</summary>
    public void ShowGroup(IReadOnlyList<ReminderNotice> notices)
    {
        ArgumentNullException.ThrowIfNull(notices);
        if (!_registered || notices.Count == 0) return;
        List<string> shown = notices.Take(3).Select(n => n.Title).ToList();
        int more = notices.Count - shown.Count;
        Send(MissedTag, Group, () => new AppNotificationBuilder()
            .AddArgument(ActionArgument, ReminderActions.Today)
            .AddText($"{notices.Count} reminders while Norn was closed")
            .AddText(string.Join(", ", shown) + (more > 0 ? $", and {more} more" : ""))
            .AddButton(Button("Show today's tasks").AddArgument(ActionArgument, ReminderActions.Today))
            .BuildNotification());
    }

    /// <summary>A newer Norn is out. Replaces the notification about an earlier one.</summary>
    public void ShowUpdate(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (!_registered) return;
        Send(UpdateTag, UpdatesGroup, () => new AppNotificationBuilder()
            .AddArgument(ActionArgument, ReminderActions.ShowUpdate)
            .AddText($"Norn {version} is available")
            .AddText("Norn closes to install it, then opens again.")
            .AddButton(Button("Download and install").AddArgument(ActionArgument, ReminderActions.InstallUpdate))
            .AddButton(Button("Details").AddArgument(ActionArgument, ReminderActions.ShowUpdate))
            .BuildNotification());
    }

    /// <summary>Takes the update notification away: Norn is up to date.</summary>
    public Task RemoveUpdateAsync() => RemoveAsync(UpdateTag, UpdatesGroup);

    /// <summary>
    /// Builds and shows a notification. A failure is logged, not thrown: this runs from timer and
    /// dispatcher callbacks, where an exception would end the app later (a stowed exception).
    /// </summary>
    private void Send(string tag, string group, Func<AppNotification> build)
    {
        try
        {
            AppNotification notification = build();
            notification.Tag = tag;
            notification.Group = group;
            _manager.Show(notification);
        }
        catch (COMException ex)
        {
            AppLog.For("Norn.Reminders").NotificationFailed(ex.HResult, ex.Message);
        }
    }

    /// <summary>
    /// A button. Windows App SDK writes a button's label into the XML unescaped (its text is
    /// escaped), so an apostrophe ends the attribute and the build fails; the typographic
    /// apostrophe reads the same and is safe whether or not that's ever fixed.
    /// </summary>
    private static AppNotificationButton Button(string label) => new(label.Replace('\'', '’'));

    /// <summary>Takes a task's reminder off screen and out of the notification center (it was completed).</summary>
    public Task RemoveAsync(string uid) => RemoveAsync(Tag(uid), Group);

    private async Task RemoveAsync(string tag, string group)
    {
        if (!_registered) return;
        try
        {
            await _manager.RemoveByTagAndGroupAsync(tag, group);
        }
        catch (COMException)
        {
            // Already gone.
        }
    }

    /// <summary>
    /// Takes away reminders whose task is no longer open (completed or deleted, here or on
    /// another device). The grouped "missed" notification stays: it only opens Today.
    /// </summary>
    public async Task RemoveStaleAsync(IReadOnlySet<string> openUids)
    {
        ArgumentNullException.ThrowIfNull(openUids);
        if (!_registered) return;
        HashSet<string> current = openUids.Select(Tag).ToHashSet(StringComparer.Ordinal);
        try
        {
            foreach (AppNotification shown in await _manager.GetAllAsync())
            {
                if (shown.Group != Group || shown.Tag == MissedTag || current.Contains(shown.Tag)) continue;
                await _manager.RemoveByTagAndGroupAsync(shown.Tag, Group);
            }
        }
        catch (COMException ex)
        {
            AppLog.For("Norn.Reminders").NotificationFailed(ex.HResult, ex.Message);
        }
    }

    private void OnInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        if (Parse(args) is { } action) Invoked?.Invoke(this, action);
    }

    private static ReminderAction? Parse(AppNotificationActivatedEventArgs args)
    {
        if (!args.Arguments.TryGetValue(ActionArgument, out string? action)) return null;
        args.Arguments.TryGetValue(UidArgument, out string? uid);
        int minutes = args.UserInput.TryGetValue(SnoozeInput, out string? chosen)
            && int.TryParse(chosen, NumberStyles.None, CultureInfo.InvariantCulture, out int m)
            ? m
            : DefaultSnoozeMinutes;
        return new ReminderAction(action, uid, minutes);
    }

    /// <summary>A notification tag is at most 64 characters; UIDs can be longer, so long ones are hashed.</summary>
    private static string Tag(string uid) =>
        uid.Length <= 64 ? uid : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uid)))[..32];

    public void Dispose()
    {
        if (!_registered) return;
        _manager.NotificationInvoked -= OnInvoked;
        _manager.Unregister();
        _registered = false;
    }
}
