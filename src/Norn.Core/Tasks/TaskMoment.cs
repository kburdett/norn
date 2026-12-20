using System.Globalization;

namespace Norn.Core.Tasks;

/// <summary>
/// A task's due or start date, in the user's local time (design: "never lose whether something
/// was date only versus date and time"). A date-only value has no <see cref="LocalTime"/>.
/// </summary>
/// <param name="Day">The local day.</param>
/// <param name="LocalTime">The local time, for a timed value.</param>
public sealed record TaskMoment(DateOnly Day, DateTime? LocalTime)
{
    /// <summary>
    /// Reads a stored due or start value. A time with a known instant is converted to local
    /// time; a floating time is the same wall time wherever you are. Null if there's no usable value.
    /// </summary>
    /// <param name="value">The stored value: <c>2026-12-08</c>, <c>2026-12-08T13:00:00</c> or <c>...Z</c>.</param>
    /// <param name="utc">The stored UTC instant, if the value has one.</param>
    /// <param name="localOffset">The local zone's offset (from the current time).</param>
    public static TaskMoment? Parse(string? value, string? utc, TimeSpan localOffset)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length == 10)
        {
            return DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date)
                ? new TaskMoment(date, null)
                : null;
        }

        DateTime local;
        if (utc is not null && DateTimeOffset.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset instant))
            local = instant.ToOffset(localOffset).DateTime;
        else if (DateTime.TryParseExact(value.TrimEnd('Z'), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime wall))
            local = wall;
        else
            return null;
        return new TaskMoment(DateOnly.FromDateTime(local), local);
    }

    /// <summary>
    /// Arrived (e.g. a start date that has begun): a date-only value from that day on; a timed
    /// value once its time is reached.
    /// </summary>
    public bool HasArrived(DateTimeOffset now) =>
        LocalTime is { } time ? time <= now.DateTime : Day <= DateOnly.FromDateTime(now.DateTime);

    /// <summary>
    /// Overdue: a date-only task from the day after its due date; a timed task once its time
    /// has passed.
    /// </summary>
    public bool IsOverdue(DateTimeOffset now) =>
        LocalTime is { } time ? time < now.DateTime : Day < DateOnly.FromDateTime(now.DateTime);

    /// <summary>
    /// Orders by when it's due. On the same day, timed tasks come before date-only ones (a
    /// date-only task is due "by the end of the day").
    /// </summary>
    public DateTime SortKey => LocalTime ?? Day.ToDateTime(TimeOnly.MaxValue);
}
