using System.Globalization;

namespace Norn.Core.Tasks;

/// <summary>
/// The text forms Norn stores dates in: <c>2026-12-08</c> for a date, <c>2026-12-08T13:00:00</c>
/// for a wall time, and <c>2026-12-08T18:00:00Z</c> for an instant.
/// </summary>
internal static class StoredDate
{
    private const string DayFormat = "yyyy-MM-dd";
    private const string WallTimeFormat = "yyyy-MM-dd'T'HH:mm:ss";
    private const string InstantFormat = WallTimeFormat + "'Z'";

    public static string Day(DateTime value) => value.ToString(DayFormat, CultureInfo.InvariantCulture);

    public static string WallTime(DateTime value) => value.ToString(WallTimeFormat, CultureInfo.InvariantCulture);

    /// <param name="utc">A time that's already in UTC.</param>
    public static string Instant(DateTime utc) => utc.ToString(InstantFormat, CultureInfo.InvariantCulture);

    public static bool TryDay(string? text, out DateOnly day) =>
        DateOnly.TryParseExact(text, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    public static bool TryWallTime(string? text, out DateTime wall) =>
        DateTime.TryParseExact(text, WallTimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out wall);

    /// <summary>Reads an instant leniently: any ISO 8601 form, as UTC if it names no offset.</summary>
    public static bool TryInstant(string? text, out DateTimeOffset instant) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out instant);
}
