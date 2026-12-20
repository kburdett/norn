using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Ics;

/// <summary>TaskEdits.SetReminders (design: "Reminders").</summary>
public class ReminderEditsTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(-5));

    private static string Task(params string[] lines) => string.Join("\r\n", [
        "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Tasks.org//EN",
        "BEGIN:VTODO", "UID:t@norn.invalid", "DTSTAMP:20261127T200000Z", "SEQUENCE:1", "SUMMARY:Pay water bill",
        "DUE;VALUE=DATE:20261204", "STATUS:NEEDS-ACTION", .. lines, "END:VTODO", "END:VCALENDAR", ""]);

    private static string[] Alarms(string ics)
    {
        string[] lines = ics.Split("\r\n");
        List<string> result = new();
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i] != "BEGIN:VALARM") continue;
            int end = Array.IndexOf(lines, "END:VALARM", i);
            result.Add(string.Join("|", lines[(i + 1)..end].Order(StringComparer.Ordinal)));
            i = end;
        }
        return [.. result];
    }

    private static IReadOnlyList<TaskAlarm> Read(string ics) => IcsItemParser.Parse(ics).Task!.Alarms;

    private static TaskAlarm BeforeDue(long seconds) => new("END", -seconds, null, "DISPLAY");

    [Theory]
    [InlineData(15 * 60, "TRIGGER;RELATED=END:-PT15M")]
    [InlineData(60 * 60, "TRIGGER;RELATED=END:-PT1H")]
    [InlineData(90 * 60, "TRIGGER;RELATED=END:-PT90M")]
    [InlineData(24 * 60 * 60, "TRIGGER;RELATED=END:-P1D")]
    [InlineData(7 * 24 * 60 * 60, "TRIGGER;RELATED=END:-P1W")]
    public void ARelativeReminderUsesItsLargestWholeUnit(long seconds, string trigger)
    {
        string ics = TaskEdits.SetReminders(Task(), [BeforeDue(seconds)], s_now);

        Assert.Equal([$"ACTION:DISPLAY|DESCRIPTION:Pay water bill|{trigger}"], Alarms(ics));
        Assert.Equal([BeforeDue(seconds)], Read(ics));
        Assert.Contains("SEQUENCE:2", ics, StringComparison.Ordinal);
    }

    [Fact]
    public void AtTheDueTimeAndRelativeToTheStart()
    {
        TaskAlarm atDue = new("END", 0, null, "DISPLAY"), beforeStart = new("START", -300, null, "DISPLAY");
        string ics = TaskEdits.SetReminders(Task(), [atDue, beforeStart], s_now);

        Assert.Equal([atDue, beforeStart], Read(ics));
        Assert.Equal("ACTION:DISPLAY|DESCRIPTION:Pay water bill|TRIGGER;RELATED=END:P0D", Alarms(ics)[0]);
        Assert.Contains(Alarms(ics), a => a.Contains("TRIGGER:-PT5M", StringComparison.Ordinal)); // START is the default: not written
    }

    [Fact]
    public void AFixedTimeIsWrittenInUtc()
    {
        TaskAlarm at = new(null, null, "2026-12-04T22:00:00Z", "DISPLAY");
        string ics = TaskEdits.SetReminders(Task(), [at], s_now);

        Assert.Equal(["ACTION:DISPLAY|DESCRIPTION:Pay water bill|TRIGGER;VALUE=DATE-TIME:20261204T220000Z"], Alarms(ics));
        Assert.Equal([at], Read(ics));
    }

    [Fact]
    public void AKeptReminderStaysExactlyAsWrittenAndARemovedOneGoes()
    {
        string ics = Task(
            "BEGIN:VALARM", "UID:alarm-1", "X-TASKS-ORG-KEEP:1", "ACTION:AUDIO", "TRIGGER;RELATED=END:-PT15M", "END:VALARM",
            "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:x", "TRIGGER;RELATED=END:-P1D", "END:VALARM");

        string edited = TaskEdits.SetReminders(ics, [new TaskAlarm("END", -900, null, "AUDIO"), BeforeDue(3600)], s_now);

        string[] alarms = Alarms(edited);
        Assert.Equal(2, alarms.Length);
        Assert.Equal("ACTION:AUDIO|TRIGGER;RELATED=END:-PT15M|UID:alarm-1|X-TASKS-ORG-KEEP:1", alarms[0]);
        Assert.Contains("-PT1H", alarms[1], StringComparison.Ordinal);
        Assert.DoesNotContain(alarms, a => a.Contains("-P1D", StringComparison.Ordinal));
    }

    [Fact]
    public void AlarmsNornDoesNotManageAreLeftAlone()
    {
        string ics = Task(
            "BEGIN:VALARM", "ACTION:EMAIL", "SUMMARY:s", "DESCRIPTION:d", "ATTENDEE:mailto:a@example.com", "TRIGGER:-PT1H", "END:VALARM",
            "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:Reminder", "X-APPLE-PROXIMITY:ARRIVE", "TRIGGER;VALUE=DATE-TIME:19760401T005545Z", "END:VALARM",
            "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:x", "TRIGGER;RELATED=END:-PT15M", "END:VALARM");

        string cleared = TaskEdits.SetReminders(ics, [], s_now);

        string[] alarms = Alarms(cleared);
        Assert.Equal(2, alarms.Length);
        Assert.Contains(alarms, a => a.Contains("ACTION:EMAIL", StringComparison.Ordinal));
        Assert.Contains(alarms, a => a.Contains("X-APPLE-PROXIMITY", StringComparison.Ordinal));
        Assert.Empty(Read(cleared));
    }

    [Fact]
    public void TheSameReminderTwiceIsKeptTwice()
    {
        string ics = TaskEdits.SetReminders(Task(), [BeforeDue(900), BeforeDue(900)], s_now);
        Assert.Equal(2, Read(ics).Count);
        Assert.Single(Read(TaskEdits.SetReminders(ics, [BeforeDue(900)], s_now)));
    }
}
