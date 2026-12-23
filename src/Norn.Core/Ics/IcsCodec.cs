using Ical.Net;
using Ical.Net.Serialization;

namespace Norn.Core.Ics;

/// <summary>
/// The one place Norn turns iCalendar text into Ical.Net objects and back (design: "Ical.Net").
/// Serialized output keeps the meaning of every property Norn didn't change, but not the
/// original formatting; the fidelity tests in Norn.Sync.Tests enforce this.
/// </summary>
/// <remarks>
/// Any project that publishes trimmed or as Native AOT must keep Ical.Net out of trimming
/// with <c>&lt;TrimmerRootAssembly Include="Ical.Net" /&gt;</c>. Ical.Net creates types by
/// reflection, and without it parsing fails at runtime.
/// </remarks>
public static class IcsCodec
{
    /// <summary>Parses an iCalendar object (one VCALENDAR).</summary>
    /// <exception cref="FormatException">The text is not a parseable iCalendar object.</exception>
    public static Calendar Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            return Calendar.Load(text) ?? throw new FormatException("Text does not contain an iCalendar object.");
        }
        catch (Exception ex) when (ex is System.Runtime.Serialization.SerializationException
            or ArgumentException or InvalidOperationException or OverflowException or IndexOutOfRangeException)
        {
            // Callers see one exception type for bad input, whatever Ical.Net threw internally.
            throw new FormatException($"Couldn't parse iCalendar data: {ex.Message}", ex);
        }
    }

    /// <summary>Serializes a calendar to iCalendar text (CRLF line endings, folded at 75 octets).</summary>
    public static string Serialize(Calendar calendar)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        return new CalendarSerializer().SerializeToString(calendar)
            ?? throw new InvalidOperationException("Ical.Net returned no output for the calendar.");
    }
}
