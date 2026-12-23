using System.Text.RegularExpressions;
using Norn.Core.Ics;

namespace Norn.Sync.Tests;

/// <summary>
/// Capture round 5 (Dec 1, 2026): how Tasks.org ends a series, completes one occurrence early,
/// and treats a series completed early. Checks the "series completed early" flag against what
/// Tasks.org actually left (<c>corpus/round-5/</c>).
/// </summary>
public partial class CorpusRoundFiveTests
{
    private static readonly DateTimeOffset s_completedOnThePhone = new(2026, 12, 1, 0, 8, 0, TimeSpan.FromHours(-5));

    /// <summary>Each VTODO in a capture file, as its own one-task calendar, by UID letter.</summary>
    private static Dictionary<string, string> Tasks(string file)
    {
        string text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "corpus", "round-5", file));
        return TodoPattern().Matches(text).ToDictionary(
            m => UidPattern().Match(m.Value).Groups["uid"].Value,
            m => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//test//EN\r\n" + m.Value + "END:VCALENDAR\r\n");
    }

    private static readonly Dictionary<string, string> s_before = Tasks("00-round5-input.ics");
    private static readonly Dictionary<string, string> s_after = Tasks("01-tasksorg.ics");

    [Fact]
    public void CompletingOneOccurrenceEarlyMatchesTasksOrgAndIsNeverFlagged()
    {
        // Q: due Dec 4, ticked off on Nov 30 (local): Dec 11, still open.
        TaskCompletion done = TaskEdits.Complete(s_before["q"], s_completedOnThePhone, TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));

        Assert.Equal(CompletionOutcome.Advanced, done.Outcome);
        Assert.Equal(IcsItemParser.Parse(s_after["q"]).Task!.Due, IcsItemParser.Parse(done.Ics).Task!.Due);
        Assert.False(TaskEdits.IsSeriesCompletedEarly(s_after["q"]));
    }

    [Theory]
    [InlineData("p")]
    [InlineData("r")]
    public void EndingASeriesInTasksOrgRemovesTheRuleSoItIsNotFlagged(string uid)
    {
        // Set an end date at the current occurrence, then completed: Tasks.org drops the RRULE.
        TaskFields task = IcsItemParser.Parse(s_after[uid]).Task!;
        Assert.Equal("COMPLETED", task.Status);
        Assert.Null(task.RecurrenceRule);
        Assert.False(task.SeriesCompletedEarly);
    }

    [Fact]
    public void UntickingInTasksOrgReopensTheSameOccurrenceAndClearsTheFlag()
    {
        Assert.True(TaskEdits.IsSeriesCompletedEarly(s_before["s"]));

        TaskFields task = IcsItemParser.Parse(s_after["s"]).Task!;
        Assert.Equal("NEEDS-ACTION", task.Status);
        Assert.Equal("2026-12-03", task.Due!.Value);
        Assert.Null(task.CompletedUtc);
        Assert.False(task.SeriesCompletedEarly);
    }

    [Fact]
    public void TasksOrgDropsNornsEndedRuleWhenItRewritesTheTaskWhichStaysUnflagged()
    {
        Assert.False(TaskEdits.IsSeriesCompletedEarly(s_before["t"]));

        TaskFields task = IcsItemParser.Parse(s_after["t"]).Task!;
        Assert.Equal("COMPLETED", task.Status);
        Assert.Null(task.RecurrenceRule);
        Assert.False(task.SeriesCompletedEarly);
    }

    [GeneratedRegex(@"BEGIN:VTODO\r\n.*?END:VTODO\r\n", RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex TodoPattern();

    [GeneratedRegex(@"(?m)^UID:norn-test-(?<uid>\w+)@", RegexOptions.None, RegexTimeoutMs)]
    private static partial Regex UidPattern();

    private const int RegexTimeoutMs = 1000;
}
