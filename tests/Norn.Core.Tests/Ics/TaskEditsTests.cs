using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Ics;

public class TaskEditsTests
{
    private static readonly DateTimeOffset s_now = new(2026, 11, 28, 12, 30, 45, TimeSpan.Zero);

    private static string Existing(params string[] extra) => string.Join("\r\n", [
        "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Tasks.org//EN",
        "BEGIN:VTODO", "UID:t@norn.invalid", "DTSTAMP:20261127T200000Z", "SEQUENCE:3",
        "SUMMARY:Old title", "STATUS:NEEDS-ACTION", "X-TASKS-ORG:keep", .. extra, "END:VTODO",
        "END:VCALENDAR", ""]);

    private static TaskFields Task(string ics) => IcsItemParser.Parse(ics).Task!;

    [Fact]
    public void NewTaskIsAParseableNeedsActionTaskFromNorn()
    {
        string ics = TaskEdits.NewTask("new@norn.invalid", "Pay water bill", s_now);

        ParsedItem item = IcsItemParser.Parse(ics);
        Assert.Equal("new@norn.invalid", item.Uid);
        Assert.Equal("Pay water bill", item.Task!.Summary);
        Assert.Equal(TodoStatus.NeedsAction, item.Task.Status);
        Assert.Contains($"PRODID:{TaskEdits.ProductId}", ics, StringComparison.Ordinal);
        Assert.Contains("DTSTAMP:20261128T123045Z", ics, StringComparison.Ordinal);
    }

    [Fact]
    public void RenameChangesTheTitleAndBumpsSequenceAndTimestamps()
    {
        string ics = TaskEdits.Rename(Existing(), "New title", s_now);

        Assert.Equal("New title", Task(ics).Summary);
        Assert.Contains("SEQUENCE:4", ics, StringComparison.Ordinal);
        Assert.Contains("DTSTAMP:20261128T123045Z", ics, StringComparison.Ordinal);
        Assert.Contains("LAST-MODIFIED:20261128T123045Z", ics, StringComparison.Ordinal);
    }

    [Fact]
    public void EditsKeepOtherClientsPropertiesAndProductId()
    {
        string ics = TaskEdits.Rename(Existing(), "New title", s_now);

        Assert.Contains("X-TASKS-ORG:keep", ics, StringComparison.Ordinal);
        Assert.Contains("PRODID:-//Tasks.org//EN", ics, StringComparison.Ordinal);
    }

    [Fact]
    public void CompleteSetsStatusCompletedTimeAndPercent()
    {
        TaskFields task = Task(TaskEdits.Complete(Existing(), s_now, TimeZoneInfo.Utc).Ics);

        Assert.Equal(TodoStatus.Completed, task.Status);
        Assert.Equal("2026-11-28T12:30:45Z", task.CompletedUtc);
        Assert.Equal(100, task.PercentComplete);
    }
}
