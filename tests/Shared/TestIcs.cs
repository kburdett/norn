namespace Norn.Tests;

/// <summary>Small iCalendar texts for tests.</summary>
internal static class TestIcs
{
    /// <summary>These lines (a component, or several) in a calendar.</summary>
    public static string Calendar(params string[] lines) =>
        string.Join("\r\n", ["BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//test//EN", .. lines, "END:VCALENDAR", ""]);

    /// <summary>A calendar with one task; <paramref name="extra"/> lines go at its end.</summary>
    public static string Todo(string uid, string summary, params string[] extra) =>
        Calendar(["BEGIN:VTODO", $"UID:{uid}", "DTSTAMP:20261127T200000Z", $"SUMMARY:{summary}", .. extra, "END:VTODO"]);
}
