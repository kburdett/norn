using Norn.Core.Ics;

namespace Norn.Core.Tests.Ics;

public class TaskEditsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 30, 45, TimeSpan.Zero);

    private static string Existing(params string[] extra) => string.Join("\r\n", [
        "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Tasks.org//EN",
        "BEGIN:VTODO", "UID:t@norn.invalid", "DTSTAMP:20261127T200000Z", "SEQUENCE:3",
        "SUMMARY:Old title", "STATUS:NEEDS-ACTION", "X-TASKS-ORG:keep", .. extra, "END:VTODO",
        "END:VCALENDAR", ""]);

    private static TaskFields Task(string ics) => IcsItemParser.Parse(ics).Task!;

    [Fact]
    public void NewTaskIsAParseableNeedsActionTaskFromNorn()
    {
        var ics = TaskEdits.NewTask("new@norn.invalid", "Pay water bill", Now);

        var item = IcsItemParser.Parse(ics);
        Assert.Equal("new@norn.invalid", item.Uid);
        Assert.Equal("Pay water bill", item.Task!.Summary);
        Assert.Equal("NEEDS-ACTION", item.Task.Status);
        Assert.Contains($"PRODID:{TaskEdits.ProductId}", ics, StringComparison.Ordinal);
        Assert.Contains("DTSTAMP:20261128T123045Z", ics, StringComparison.Ordinal);
    }

    [Fact]
    public void RenameChangesTheTitleAndBumpsSequenceAndTimestamps()
    {
        var ics = TaskEdits.Rename(Existing(), "New title", Now);

        Assert.Equal("New title", Task(ics).Summary);
        Assert.Contains("SEQUENCE:4", ics, StringComparison.Ordinal);
        Assert.Contains("DTSTAMP:20261128T123045Z", ics, StringComparison.Ordinal);
        Assert.Contains("LAST-MODIFIED:20261128T123045Z", ics, StringComparison.Ordinal);
    }

    [Fact]
    public void EditsKeepOtherClientsPropertiesAndProductId()
    {
        var ics = TaskEdits.Rename(Existing(), "New title", Now);

        Assert.Contains("X-TASKS-ORG:keep", ics, StringComparison.Ordinal);
        Assert.Contains("PRODID:-//Tasks.org//EN", ics, StringComparison.Ordinal);
    }

    [Fact]
    public void CompleteSetsStatusCompletedTimeAndPercent()
    {
        var task = Task(TaskEdits.Complete(Existing(), Now));

        Assert.Equal("COMPLETED", task.Status);
        Assert.Equal("2026-11-28T12:30:45Z", task.CompletedUtc);
        Assert.Equal(100, task.PercentComplete);
    }

    [Fact]
    public void CompletingARecurringTaskIsNotSupportedYet()
    {
        var recurring = Existing("DTSTART;VALUE=DATE:20261207", "DUE;VALUE=DATE:20261207", "RRULE:FREQ=WEEKLY");
        Assert.Throws<NotSupportedException>(() => TaskEdits.Complete(recurring, Now));
    }
}
