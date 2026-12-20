using System.Globalization;
using Microsoft.UI.Dispatching;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.Services;

/// <summary>
/// Shows reminders when they come due (design: "Reminders"). A timer is set for the next one;
/// each check shows what came due since the last check (so each reminder fires once, and those
/// missed while Norn was closed show on start, grouped when there are more than three) and
/// snoozes that ran out. Runs on the UI thread; <see cref="Refresh"/> after the tasks change.
/// </summary>
public sealed partial class ReminderService : IDisposable
{
    /// <summary>More than this many at once (missed while closed) are grouped into one notification.</summary>
    public const int GroupAbove = 3;

    /// <summary>Checks at least this often, so sleep, clock changes and zone changes are caught up.</summary>
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);

    private readonly PimStore _store;
    private readonly TimeProvider _clock;
    private readonly ReminderNotifier _notifier;
    private readonly DispatcherQueueTimer _timer;
    private readonly ReminderState _state = ReminderState.Load();
    private bool _started;
    private bool _disposed;

    public ReminderService(PimStore store, DispatcherQueue ui, TimeProvider clock, ReminderNotifier notifier)
    {
        ArgumentNullException.ThrowIfNull(ui);
        _store = store;
        _clock = clock;
        _notifier = notifier;
        _timer = ui.CreateTimer();
        _timer.IsRepeating = false;
        _timer.OnTick(() => Check(startup: false));
    }

    /// <summary>The first check: shows what was missed while Norn was closed.</summary>
    public void Start()
    {
        if (_disposed) return;
        _started = true;
        Check(startup: true);
    }

    /// <summary>The tasks changed (a sync, an edit): show anything now due and reset the timer.</summary>
    public void Refresh()
    {
        if (_started && !_disposed) Check(startup: false);
    }

    /// <summary>Shows the task's reminder again after <paramref name="minutes"/>.</summary>
    public void Snooze(string uid, int minutes)
    {
        _state.Snoozes.RemoveAll(s => s.Uid == uid);
        _state.Snoozes.Add(new SnoozedReminder { Uid = uid, UntilUtc = _clock.GetUtcNow().AddMinutes(Math.Clamp(minutes, 1, 7 * 24 * 60)) });
        _state.Save();
        Refresh();
    }

    private void Check(bool startup)
    {
        // Work queued on the UI thread can run after the window closed and the store with it.
        if (_disposed) return;
        _timer.Stop();
        var now = _clock.GetUtcNow();
        var zone = TimeZoneInfo.Local;
        var sources = _store.GetReminders();

        // First run ever: start from now, so a new install doesn't replay every old reminder.
        var checkedUntil = _state.CheckedUntilUtc ?? now;
        var due = Reminders.Due(sources, s => s.FireAt(zone), checkedUntil, now)
            .GroupBy(s => s.Uid, StringComparer.Ordinal).Select(g => g.Last()) // two reminders of one task at once: one notification
            .ToList();

        // Snoozes that ran out, for tasks still open (completed or deleted since: dropped).
        var snoozed = _state.Snoozes.Where(s => s.UntilUtc <= now).ToList();
        _state.Snoozes.RemoveAll(s => s.UntilUtc <= now);
        var snoozedNotices = snoozed
            .Where(s => due.All(d => d.Uid != s.Uid))
            .Select(s => SnoozedNotice(s.Uid, now))
            .OfType<ReminderNotice>()
            .ToList();

        _state.CheckedUntilUtc = now;
        _state.Save();

        // A reminder still on screen for a task that's since been completed or deleted goes.
        _notifier.RemoveStaleAsync(_store.GetOpenTaskUids()).Forget();

        var notices = due.Select(s => Notice(s, now)).Concat(snoozedNotices).ToList();
        var log = AppLog.For("Norn.Reminders");
        if (startup && notices.Count > GroupAbove)
        {
            log.ShowingReminders(notices.Count, " (grouped)");
            _notifier.ShowGroup(notices);
        }
        else if (notices.Count > 0)
        {
            log.ShowingReminders(notices.Count, "");
            foreach (var notice in notices) _notifier.Show(notice);
        }

        // Next: the soonest reminder or snooze still to come.
        var next = new[] { Reminders.Next(sources, s => s.FireAt(zone), now), _state.Snoozes.Select(s => (DateTimeOffset?)s.UntilUtc).Min() }
            .Where(t => t is not null).Min();
        var wait = next is { } at ? at - now : MaxWait;
        _timer.Interval = wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait > MaxWait ? MaxWait : wait;
        _timer.Start();
    }

    private static ReminderNotice Notice(ReminderSource source, DateTimeOffset now)
    {
        var culture = CultureInfo.CurrentCulture;
        var local = now.ToLocalTime();
        var due = DueText.Describe(source.Due, source.DueUtc, local, culture)?.Text;
        var start = due is null ? DueText.Describe(source.Start, source.StartUtc, local, culture)?.Text : null;
        var when = due is not null ? $"Due {due}" : start is not null ? $"Starts {start}" : null;
        return new ReminderNotice(source.Uid, source.Summary ?? "(no title)", when is null ? source.ListName : $"{when} · {source.ListName}");
    }

    /// <summary>A snoozed reminder's notification, if its task is still open (it may have no reminder left to schedule).</summary>
    private ReminderNotice? SnoozedNotice(string uid, DateTimeOffset now)
    {
        var items = _store.FindItemsByUid(uid);
        var item = items.Count > 0 ? items[0] : null;
        if (item is null || _store.GetTaskDetail(item.Id) is not { } detail || detail.Task is not { } task) return null;
        if (task.Status is "COMPLETED" or "CANCELLED") return null;
        var source = new ReminderSource(item.Id, uid, task.Summary, detail.ListName,
            task.Due?.Value, task.Due?.Utc, task.Start?.Value, task.Start?.Utc, new TaskAlarm(null, null, null, "DISPLAY"));
        return Notice(source, now);
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
    }
}
