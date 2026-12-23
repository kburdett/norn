namespace Norn.Core.Tasks;

/// <summary>
/// Between wall times in the user's zone and instants. The one place that decides what a wall time
/// means when a daylight saving change skips it or repeats it, as RFC 5545 does.
/// </summary>
public static class LocalTimes
{
    /// <summary>
    /// The instant of <paramref name="wall"/> in <paramref name="zone"/>, with the zone's offset
    /// then. A time the clocks skip moves on by as much as they do; one that happens twice is the first.
    /// </summary>
    public static DateTimeOffset AtWall(DateTime wall, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        // The first and last days there are: an offset could put them out of range.
        if (wall < DateTime.MinValue.AddDays(1) || wall > DateTime.MaxValue.AddDays(-1)) return new DateTimeOffset(wall, TimeSpan.Zero);

        if (zone.IsInvalidTime(wall))
        {
            DateTime before = wall;
            while (zone.IsInvalidTime(before)) before = before.AddMinutes(-15);
            return TimeZoneInfo.ConvertTime(new DateTimeOffset(wall, zone.GetUtcOffset(before)), zone);
        }
        return new DateTimeOffset(wall, zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall));
    }

    /// <summary>The zone's IANA ID, such as <c>America/New_York</c>: what CalDAV clients expect in a TZID.</summary>
    public static string IanaId(TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return zone.HasIanaId ? zone.Id
            : TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out string? iana) ? iana
            : "UTC";
    }
}
