using System.Globalization;
using Norn.App.ViewModels;
using Norn.Core.Tasks;

namespace Norn.App.Tests;

/// <summary>The repeat editor, and what the pane saves from it. It's Wednesday, December 2, 2026.</summary>
public sealed class RepeatEditorTests : AppTestBase
{
    private static readonly DateOnly s_today = new(2026, 12, 2);

    private static RepeatEditorViewModel Editor(string? rule, DateOnly? date, bool afterCompletion = false) =>
        new(RepeatRule.Parse(rule, TimeZoneInfo.Utc), afterCompletion, unreadable: false, date, s_today, DayOfWeek.Sunday, CultureInfo.GetCultureInfo("en-US"));

    private static RepeatEditorViewModel Edit(MainViewModel main) => main.Detail!.EditRepeat(DayOfWeek.Monday);

    [Fact]
    public void ANewRepeatStartsWeeklyOnTheDueDay()
    {
        RepeatEditorViewModel editor = Editor(null, new DateOnly(2026, 12, 4));
        Assert.Equal(["Sunday", "Monday"], editor.Days.Take(2).Select(d => d.Name));
        Assert.Equal("FREQ=WEEKLY;BYDAY=FR", editor.Rule!.ToRuleText());
        Assert.Equal("Every week on Fri\nThen Fri, Dec 11 · Fri, Dec 18 · Fri, Dec 25", editor.Preview);
        Assert.Equal("week", editor.UnitText);
        editor.Interval = 2;
        Assert.Equal("weeks", editor.UnitText);
    }

    [Theory]
    [InlineData("FREQ=WEEKLY")]
    [InlineData("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,TH;WKST=SU")]
    [InlineData("FREQ=MONTHLY")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=4")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=20")]
    [InlineData("FREQ=MONTHLY;BYDAY=2TU")]
    [InlineData("FREQ=YEARLY;UNTIL=20301231")]
    [InlineData("FREQ=DAILY;INTERVAL=3;COUNT=5")]
    public void OpeningARuleChangesNothing(string rule) =>
        Assert.Equal(rule, Editor(rule, new DateOnly(2026, 12, 4)).Rule!.ToRuleText());

    [Fact]
    public void MonthlyChoicesFitTheDueDate()
    {
        Assert.Equal(["On the 4th", "On the 1st Friday"], Editor(null, new DateOnly(2026, 12, 4)).MonthlyChoices);
        Assert.Equal(["On the 31st", "On the last Thursday", "On the last day"], Editor(null, new DateOnly(2026, 12, 31)).MonthlyChoices);
        RepeatEditorViewModel own = Editor("FREQ=MONTHLY;BYDAY=2TU", new DateOnly(2026, 12, 4));
        Assert.Equal("On the 2nd Tuesday", own.MonthlyChoices[own.MonthlyIndex]);
    }

    [Fact]
    public void WhatIsMissingOrWrongIsSaidAndCantBeSaved()
    {
        RepeatEditorViewModel editor = Editor(null, new DateOnly(2026, 12, 4));
        editor.Interval = double.NaN;
        Assert.False(editor.CanSave);
        editor.Interval = 1;
        Assert.True(editor.CanSave);
        editor.Days.Single(d => d.IsOn).IsOn = false;
        Assert.Equal("Choose at least one day.", editor.Preview);
        editor.UnitIndex = (int)RepeatUnit.Day;
        Assert.True(editor.CanSave);
        editor.EndIndex = 1;
        editor.EndDate = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
        Assert.False(editor.CanSave);
        Assert.StartsWith("It can't end before Fri, Dec 4", editor.Preview, StringComparison.Ordinal);
        editor.EndIndex = 2;
        editor.EndCount = 1;
        Assert.Equal("Every day · last time\nNo more dates after this one", editor.Preview);
        editor.EndIndex = -1; // a picker loading its choices
        Assert.Equal(2, editor.EndIndex);
    }

    [Fact]
    public Task ATaskWithNoDateCanBeMadeToRepeatAndUndone()
    {
        long id = AddTask(Inbox, "Water plants");
        return WithMainAsync(async main =>
        {
            main.OpenDetail(id);
            Assert.Equal("None", main.Detail!.RepeatLabel);
            RepeatEditorViewModel editor = Edit(main);
            editor.UnitIndex = (int)RepeatUnit.Day;
            editor.Interval = 3;
            editor.AfterCompletion = true;
            Assert.Contains("First due", editor.Preview, StringComparison.Ordinal);
            await main.Detail.SaveRepeatAsync(editor);

            Assert.Equal("Every 3 days after completion", main.Detail!.RepeatText);
            Assert.True(main.Detail.HasDueDate);
            Assert.Equal(("FREQ=DAILY;INTERVAL=3", "2026-12-02", "2026-12-02"),
                (Stored("Water plants").RecurrenceRule, Stored("Water plants").Due, Stored("Water plants").Start));
            Assert.True(Edit(main).AfterCompletion);

            await main.UndoAsync();
            Assert.Null(Stored("Water plants").RecurrenceRule);
            Assert.Null(Stored("Water plants").Due);
            Assert.False(main.Detail!.HasRepeat);
        });
    }

    [Fact]
    public Task AnUnchangedRuleIsntSavedAndStoppingLeavesTheTask()
    {
        long id = AddTask(Inbox, "Bins", "DTSTART;VALUE=DATE:20261204", "DUE;VALUE=DATE:20261204", "RRULE:FREQ=WEEKLY");
        return WithMainAsync(async main =>
        {
            main.OpenDetail(id);
            await main.Detail!.SaveRepeatAsync(Edit(main));
            Assert.Empty(main.History);
            await main.Detail.StopRepeatingAsync();
            Assert.False(main.Detail!.HasRepeat);
            Assert.Null(Stored("Bins").RecurrenceRule);
            Assert.Equal("2026-12-04", Stored("Bins").Due);
        });
    }

    [Fact]
    public Task ARuleTheEditorCantShowIsReplacedOnlyOnSaving()
    {
        long id = AddTask(Inbox, "Rent", "DUE;VALUE=DATE:20261231", "RRULE:FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1");
        return WithMainAsync(async main =>
        {
            main.OpenDetail(id);
            RepeatEditorViewModel editor = Edit(main);
            Assert.True(editor.ReplacesRule);
            Assert.Contains("BYSETPOS", Stored("Rent").RecurrenceRule!, StringComparison.Ordinal);
            await main.Detail!.SaveRepeatAsync(editor);
            Assert.Equal("FREQ=WEEKLY;BYDAY=TH", Stored("Rent").RecurrenceRule);
            Assert.False(Edit(main).ReplacesRule);
        });
    }

    [Fact]
    public Task TheStartFollowsTheDueDateWhileTheyAreTheSame()
    {
        long id = AddTask(Inbox, "Bins", "DTSTART;VALUE=DATE:20261204", "DUE;VALUE=DATE:20261204", "RRULE:FREQ=WEEKLY");
        return WithMainAsync(async main =>
        {
            main.OpenDetail(id);
            await main.Detail!.PickDueDateAsync(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero));
            Assert.Equal("", main.Detail!.Problem);
            Assert.Equal(("2026-12-03", "2026-12-03"), (Stored("Bins").Start, Stored("Bins").Due));

            await main.Detail.ClearStartCommand.ExecuteAsync(null);
            await main.Detail!.ClearDueCommand.ExecuteAsync(null); // its last date
            Assert.True(main.Detail!.HasProblem);
            Assert.True(main.Detail.HasDueDate);
            Assert.Equal("2026-12-03", Stored("Bins").Due);
        });
    }

    [Fact]
    public Task ACompletedTasksRepeatCantBeEdited()
    {
        long id = AddTask(Inbox, "Done", "STATUS:COMPLETED", "COMPLETED:20261201T080000Z");
        return WithMainAsync(async main =>
        {
            main.OpenDetail(id);
            Assert.False(main.Detail!.CanEditRepeat);
            await main.Detail.SaveRepeatAsync(Edit(main));
            Assert.Null(Stored("Done").RecurrenceRule);
        });
    }
}
