using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.Services;

/// <summary>
/// Shows reminders when they come due (design: "Reminders"). A timer is set for the next one;
/// each check shows what came due since the last check (so each reminder fires once, and those
/// missed while Norn was closed show on start, grouped when there are more than three) and
/// snoozes that ran out. Called on the UI thread, which alone changes the state and shows
/// notifications; the tasks are read, and the state saved, off it. <see cref="Refresh"/> after the
/// tasks change.
/// </summary>
public sealed partial class ReminderService : IDisposable, IAsyncDisposable
{
    /// <summary>More than this many at once (missed while closed) are grouped into one notification.</summary>
    public const int GroupAbove = 3;

    /// <summary>Checks at least this often, so sleep, clock changes and zone changes are caught up.</summary>
    private static readonly TimeSpan s_maxWait = TimeSpan.FromMinutes(5);

    private readonly StoreReader _reader;
    private readonly TimeProvider _clock;
    private readonly ReminderNotifier _notifier;
    private readonly DispatcherQueueTimer _timer;
    private readonly ReminderState _state = ReminderState.Load();
    private Task _checking = Task.CompletedTask;
    private bool _checkWanted;
    private bool _groupMissed; // until the first check is done
    private bool _started;
    private bool _disposed;

    public ReminderService(DispatcherQueue ui, TimeProvider clock, ReminderNotifier notifier)
    {
        ArgumentNullException.ThrowIfNull(ui);
        _clock = clock;
        _reader = new StoreReader(AppPaths.Database, clock);
        _notifier = notifier;
        _timer = ui.CreateTimer();
        _timer.IsRepeating = false;
        _timer.OnTick(Check);
    }

    /// <summary>The first check: shows what was missed while Norn was closed.</summary>
    public void Start()
    {
        if (_disposed) return;
        _started = true;
        _groupMissed = true;
        Check();
    }

    /// <summary>The tasks changed (a sync, an edit): show anything now due and reset the timer.</summary>
    public void Refresh()
    {
        if (_started) Check();
    }

    /// <summary>Shows the task's reminder again after <paramref name="minutes"/>.</summary>
    public void Snooze(string uid, int minutes)
    {
        _state.Snoozes.RemoveAll(s => s.Uid == uid);
        _state.Snoozes.Add(new SnoozedReminder { Uid = uid, UntilUtc = _clock.GetUtcNow().AddMinutes(Math.Clamp(minutes, 1, 7 * 24 * 60)) });
        _state.SaveAsync().Forget();
        Refresh();
    }

    /// <summary>Checks now, or, if a check is under way, again once it's done: two never overlap.</summary>
    private void Check()
    {
        // Work queued on the UI thread can run after the window closed.
        if (_disposed) return;
        _timer.Stop();
        _checkWanted = true;
        if (!_checking.IsCompleted) return;
        _checking = CheckAsync();
        _checking.Forget();
    }

    private async Task CheckAsync()
    {
        await Task.Yield(); // so that _checking is set before anything is shown
        TimeSpan wait = s_maxWait;
        while (_checkWanted && !_disposed)
        {
            _checkWanted = false;
            try
            {
                wait = await CheckOnceAsync();
            }
#pragma warning disable CA1031 // Reported; the timer is still set, so one failed read doesn't end reminders.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                UiErrors.Report(ex);
                wait = s_maxWait;
            }
        }
        if (_disposed) return;
        _timer.Interval = wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait > s_maxWait ? s_maxWait : wait;
        _timer.Start();
    }

    /// <returns>How long until the next reminder or snooze.</returns>
    private async Task<TimeSpan> CheckOnceAsync()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        // First run ever: start from now, so a new install doesn't replay every old reminder.
        DateTimeOffset checkedUntil = _state.CheckedUntilUtc ?? now;
        List<SnoozedReminder> ranOut = _state.Snoozes.Where(s => s.UntilUtc <= now).ToList();
        TimeZoneInfo.ClearCachedData(); // .NET keeps the zone it first saw; Windows' may have changed since
        TimeZoneInfo zone = _clock.LocalTimeZone;
        CultureInfo culture = CultureInfo.CurrentCulture;
        Found found = await _reader.ReadAsync(store => Read(store, checkedUntil, now, ranOut, zone, culture));

        // Nothing has been marked as checked yet, so what's dropped here is found again: by the
        // next check if the tasks changed during the read, or on the next start if Norn is closing.
        if (_disposed || _checkWanted) return s_maxWait;

        // A snooze replaced during the read (snoozed again) is no longer in the list, and isn't shown.
        List<ReminderNotice> notices = [.. found.Due, .. found.Snoozed.Where(s => _state.Snoozes.Contains(s.Snooze)).Select(s => s.Notice)];
        _state.Snoozes.RemoveAll(ranOut.Contains);
        _state.CheckedUntilUtc = now;
        _state.SaveAsync().Forget();

        // A reminder still on screen for a task that's since been completed or deleted goes.
        _notifier.RemoveStaleAsync(found.OpenUids).Forget();

        bool startup = _groupMissed;
        _groupMissed = false;
        ILogger log = AppLog.For("Norn.Reminders");
        if (startup && notices.Count > GroupAbove)
        {
            log.ShowingReminders(notices.Count, " (grouped)");
            _notifier.ShowGroup(notices);
        }
        else if (notices.Count > 0)
        {
            log.ShowingReminders(notices.Count, "");
            foreach (ReminderNotice notice in notices) _notifier.Show(notice);
        }

        // Next: the soonest reminder or snooze still to come.
        DateTimeOffset? next = new[] { found.Next, _state.Snoozes.Select(s => (DateTimeOffset?)s.UntilUtc).Min() }
            .Where(t => t is not null).Min();
        return next is { } at ? at - now : s_maxWait;
    }

    /// <summary>What a check reads: what to show, which tasks are open, and when the next reminder is.</summary>
    private sealed record Found(
        IReadOnlyList<ReminderNotice> Due,
        IReadOnlyList<(SnoozedReminder Snooze, ReminderNotice Notice)> Snoozed,
        IReadOnlySet<string> OpenUids,
        DateTimeOffset? Next);

    /// <summary>The reading half of a check, on the thread pool: it's given what it needs, and changes nothing.</summary>
    private static Found Read(
        PimStore store, DateTimeOffset checkedUntil, DateTimeOffset now, List<SnoozedReminder> ranOut, TimeZoneInfo zone, CultureInfo culture)
    {
        IReadOnlyList<ReminderSource> sources = store.GetReminders();
        List<ReminderSource> due = Reminders.Due(sources, s => s.FireAt(zone), checkedUntil, now)
            .GroupBy(s => s.Uid, StringComparer.Ordinal).Select(g => g.Last()) // two reminders of one task at once: one notification
            .ToList();

        // Snoozes that ran out, for tasks still open (completed or deleted since: dropped).
        List<(SnoozedReminder, ReminderNotice)> snoozed = new();
        foreach (SnoozedReminder snooze in ranOut.Where(s => due.All(d => d.Uid != s.Uid)))
            if (SnoozedNotice(store, snooze.Uid, now, zone, culture) is { } notice) snoozed.Add((snooze, notice));

        return new Found(due.Select(s => Notice(s, now, zone, culture)).ToList(), snoozed, store.GetOpenTaskUids(),
            Reminders.Next(sources, s => s.FireAt(zone), now));
    }

    private static ReminderNotice Notice(ReminderSource source, DateTimeOffset now, TimeZoneInfo zone, CultureInfo culture)
    {
        DateTimeOffset local = TimeZoneInfo.ConvertTime(now, zone);
        string? due = DueText.Describe(source.Due, source.DueUtc, local, zone, culture)?.Text;
        string? start = due is null ? DueText.Describe(source.Start, source.StartUtc, local, zone, culture)?.Text : null;
        string? when = due is not null ? $"Due {due}" : start is not null ? $"Starts {start}" : null;
        return new ReminderNotice(source.Uid, source.Summary ?? "(no title)", when is null ? source.ListName : $"{when} · {source.ListName}");
    }

    /// <summary>A snoozed reminder's notification, if its task is still open (it may have no reminder left to schedule).</summary>
    private static ReminderNotice? SnoozedNotice(PimStore store, string uid, DateTimeOffset now, TimeZoneInfo zone, CultureInfo culture)
    {
        IReadOnlyList<StoredItem> items = store.FindItemsByUid(uid);
        StoredItem? item = items.Count > 0 ? items[0] : null;
        if (item is null || store.GetTaskDetail(item.Id) is not { } detail || detail.Task is not { } task) return null;
        if (!task.IsOpen) return null;
        ReminderSource source = new(uid, task.Summary, detail.ListName,
            task.Due?.Value, task.Due?.Utc, task.Start?.Value, task.Start?.Utc, new TaskAlarm(null, null, null, "DISPLAY"));
        return Notice(source, now, zone, culture);
    }

    private Task _closing = Task.CompletedTask;

    /// <summary>Stops checking at once. The connection closes after the last read (see <see cref="DisposeAsync"/>).</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _closing = Task.WhenAll(_state.WhenSavedAsync(), _reader.DisposeAsync().AsTask());
    }

    /// <summary>
    /// Waits for the state to be saved, and for the last read to finish and its connection to
    /// close. From any thread, after <see cref="Dispose"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _closing.ConfigureAwait(false);
    }
}
