namespace Norn.Core.Tasks;

/// <summary>
/// A task's due or start date, in the user's local time (design: "never lose whether something
/// was date only versus date and time"). A date-only value has no <see cref="LocalTime"/>.
/// </summary>
/// <param name="Day">The local day.</param>
/// <param name="At">When it is, for a timed value, with the local zone's offset on that date.</param>
public sealed record TaskMoment(DateOnly Day, DateTimeOffset? At)
{
    /// <summary>The local time, for a timed value.</summary>
    public DateTime? LocalTime => At?.DateTime;

    /// <summary>
    /// Reads a stored due or start value. A time with a known instant is converted to local
    /// time; a floating time is the same wall time wherever you are. Null if there's no usable value.
    /// </summary>
    /// <param name="value">The stored value: <c>2026-12-08</c>, <c>2026-12-08T13:00:00</c> or <c>...Z</c>.</param>
    /// <param name="utc">The stored UTC instant, if the value has one.</param>
    /// <param name="zone">The local zone. Not its offset now: that can differ on the task's date.</param>
    public static TaskMoment? Parse(string? value, string? utc, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length == 10)
        {
            return StoredDate.TryDay(value, out DateOnly date) ? new TaskMoment(date, null) : null;
        }

        DateTimeOffset local;
        if (StoredDate.TryInstant(utc ?? (value.EndsWith('Z') ? value : null), out DateTimeOffset instant))
            local = TimeZoneInfo.ConvertTime(instant, zone);
        else if (StoredDate.TryWallTime(value, out DateTime wall))
            local = LocalTimes.AtWall(wall, zone);
        else
            return null;
        return new TaskMoment(DateOnly.FromDateTime(local.DateTime), local);
    }

    /// <summary>
    /// Arrived (e.g. a start date that has begun): a date-only value from that day on; a timed
    /// value once its time is reached.
    /// </summary>
    public bool HasArrived(DateTimeOffset now) =>
        At is { } time ? time <= now : Day <= DateOnly.FromDateTime(now.DateTime);

    /// <summary>
    /// Overdue: a date-only task from the day after its due date; a timed task once its time
    /// has passed.
    /// </summary>
    public bool IsOverdue(DateTimeOffset now) =>
        At is { } time ? time < now : Day < DateOnly.FromDateTime(now.DateTime);

    /// <summary>It arrived or became overdue after <paramref name="before"/>, up to <paramref name="now"/>.</summary>
    public bool ChangedBetween(DateTimeOffset before, DateTimeOffset now) =>
        HasArrived(before) != HasArrived(now) || IsOverdue(before) != IsOverdue(now);

    /// <summary>
    /// Orders by when it's due. On the same day, timed tasks come before date-only ones (a
    /// date-only task is due "by the end of the day").
    /// </summary>
    public DateTime SortKey => LocalTime ?? Day.ToDateTime(TimeOnly.MaxValue);
}
