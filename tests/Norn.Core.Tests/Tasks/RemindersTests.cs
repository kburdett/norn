using System.Globalization;
using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

/// <summary>Reading reminders (VALARM) and working out when they fire (design: "Reminders").</summary>
public class RemindersTests
{
    private static readonly TimeZoneInfo s_newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static string Task(params string[] lines) => string.Join("\r\n", [
        "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Tasks.org//EN",
        "BEGIN:VTODO", "UID:r@norn.invalid", "DTSTAMP:20261127T200000Z", "SUMMARY:Test", .. lines, "END:VTODO", "END:VCALENDAR", ""]);

    private static string Alarm(params string[] lines) => string.Join("\r\n", ["BEGIN:VALARM", .. lines, "END:VALARM"]);

    private static IReadOnlyList<TaskAlarm> Alarms(string ics) => IcsItemParser.Parse(ics).Task!.Alarms;

    private static DateTimeOffset Utc(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture);

    [Fact]
    public void ReadsTasksOrgsReminderBeforeTheDueTime()
    {
        // Round 1, task I: what Tasks.org writes for "30 minutes before due".
        TaskAlarm alarm = Assert.Single(Alarms(Task("DUE:20261209T140000Z", Alarm("TRIGGER;RELATED=END:-PT30M", "ACTION:DISPLAY", "DESCRIPTION:Default Tasks.org description"))));
        Assert.Equal(new TaskAlarm("END", -1800, null, "DISPLAY"), alarm);
    }

    [Fact]
    public void ARelativeTriggerWithoutRelatedIsFromTheStart()
    {
        TaskAlarm alarm = Assert.Single(Alarms(Task(Alarm("TRIGGER:PT15M", "ACTION:AUDIO"))));
        Assert.Equal(new TaskAlarm("START", 900, null, "AUDIO"), alarm);
    }

    [Fact]
    public void ReadsAFixedTime()
    {
        TaskAlarm alarm = Assert.Single(Alarms(Task(Alarm("TRIGGER;VALUE=DATE-TIME:20261208T150000Z", "ACTION:DISPLAY"))));
        Assert.Equal(new TaskAlarm(null, null, "2026-12-08T15:00:00Z", "DISPLAY"), alarm);
    }

    [Fact]
    public void SkipsEmailAlarmsAndApplesLocationAlarms()
    {
        string ics = Task(
            Alarm("TRIGGER:-PT5M", "ACTION:EMAIL", "SUMMARY:x", "DESCRIPTION:x", "ATTENDEE:mailto:a@example.com"),
            Alarm("TRIGGER;VALUE=DATE-TIME:19760401T005545Z", "ACTION:DISPLAY", "X-APPLE-PROXIMITY:ARRIVE"));
        Assert.Empty(Alarms(ics));
    }

    [Fact]
    public void FiresRelativeToTheDueTimeInItsZone()
    {
        TaskAlarm alarm = new("END", -1800, null, "DISPLAY");
        Assert.Equal(Utc("2026-12-09T13:30:00Z"), Reminders.TriggerAt(alarm, "2026-12-09T09:00:00", "2026-12-09T14:00:00Z", null, null, s_newYork));
    }

    [Fact]
    public void AFloatingTimeIsLocalWallTime()
    {
        TaskAlarm alarm = new("START", 0, null, "DISPLAY");
        // 9:00 floating in New York in summer is 13:00 UTC; in winter 14:00 UTC.
        Assert.Equal(Utc("2026-07-01T13:00:00Z"), Reminders.TriggerAt(alarm, null, null, "2026-07-01T09:00:00", null, s_newYork));
        Assert.Equal(Utc("2026-12-01T14:00:00Z"), Reminders.TriggerAt(alarm, null, null, "2026-12-01T09:00:00", null, s_newYork));
    }

    [Fact]
    public void ADateOnlyDateCountsAsNineInTheMorning()
    {
        TaskAlarm alarm = new("END", -1800, null, "DISPLAY");
        Assert.Equal(Utc("2026-12-04T13:30:00Z"), Reminders.TriggerAt(alarm, "2026-12-04", null, null, null, s_newYork));
    }

    [Fact]
    public void AReminderRelativeToAMissingDateNeverFires()
    {
        Assert.Null(Reminders.TriggerAt(new TaskAlarm("END", -1800, null, "DISPLAY"), null, null, "2026-12-04", null, s_newYork));
        Assert.Null(Reminders.TriggerAt(new TaskAlarm("START", 0, null, "DISPLAY"), "2026-12-04", null, null, null, s_newYork));
    }

    [Fact]
    public void EachReminderIsDueOnceAfterTheLastCheck()
    {
        DateTimeOffset[] times = new[] { Utc("2026-12-01T08:00:00Z"), Utc("2026-12-01T09:00:00Z"), Utc("2026-12-01T10:00:00Z"), Utc("2026-12-01T11:00:00Z") };
        IReadOnlyList<DateTimeOffset> due = Reminders.Due(times, t => t, checkedUntil: Utc("2026-12-01T08:00:00Z"), now: Utc("2026-12-01T10:00:00Z"));
        Assert.Equal([times[1], times[2]], due); // 8:00 was shown last time; 11:00 hasn't come yet

        Assert.Equal(times[3], Reminders.Next(times, t => t, Utc("2026-12-01T10:00:00Z")));
        Assert.Null(Reminders.Next(times, t => t, Utc("2026-12-01T12:00:00Z")));
    }
}
