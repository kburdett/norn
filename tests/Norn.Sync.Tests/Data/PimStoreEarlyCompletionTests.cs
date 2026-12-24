using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>A series completed early by another app: flagged, repaired, or kept as ended on purpose.</summary>
public sealed class PimStoreEarlyCompletionTests : PimStoreTestBase
{
    private static readonly DateTimeOffset s_now = new(2026, 11, 30, 12, 0, 0, TimeSpan.FromHours(-5));


    public PimStoreEarlyCompletionTests()
    {
        Pull(
            // Round 5, task S: what Thunderbird leaves.
            Item("s", "STATUS:COMPLETED", "COMPLETED:20261130T170000Z", "PERCENT-COMPLETE:100",
                "DTSTART;VALUE=DATE:20261203", "DUE;VALUE=DATE:20261203", "RRULE:FREQ=WEEKLY", "X-MOZ-GENERATION:1"),
            Item("s-sub", "STATUS:COMPLETED", "RELATED-TO;RELTYPE=PARENT:s"),
            // A series that really is over (round 2, task F).
            Item("f", "STATUS:COMPLETED", "DUE;VALUE=DATE:20261227", "RRULE:FREQ=WEEKLY;UNTIL=20261231"),
            Item("open", "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261203", "RRULE:FREQ=WEEKLY"));
    }

    private StoredTask Task(string uid) => Store.GetTasks(List.Id).Single(t => t.Uid == uid);

    private string Raw(string uid) => Store.FindItemsByUid(uid).Single().RawIcs;

    [Fact]
    public void FlagsOnlyASeriesCompletedWithDatesLeft()
    {
        Assert.True(Task("s").SeriesCompletedEarly);
        Assert.False(Task("f").SeriesCompletedEarly);
        Assert.False(Task("open").SeriesCompletedEarly);
    }

    [Fact]
    public void ItsListCountsTheTasksThatNeedDoing()
    {
        Store.ApplyPull(List.Id, [new ItemFromServer("/cal/tasks/bad.ics", "\"1\"", "not iCalendar")], [], new CollectionSyncState("t2", null));
        Assert.Equal(["bad.ics", "open", "s"], Store.GetTasks().Where(t => t.NeedsDoing).Select(t => t.Uid ?? "bad.ics").Order(StringComparer.Ordinal));

        Assert.Equal(3, Store.GetTaskLists().Single().OpenTasks);

        Store.ConfirmSeriesEnded(Task("s").ItemId, s_now);

        Assert.Equal(2, Store.GetTaskLists().Single().OpenTasks);
    }

    [Fact]
    public void RepairReopensAtTheNextDateWithItsSubtasks()
    {
        Store.RepairEarlyCompletion(Task("s").ItemId, s_now);

        StoredTask repaired = Task("s");
        Assert.False(repaired.SeriesCompletedEarly);
        Assert.Equal("NEEDS-ACTION", repaired.Status);
        Assert.Equal("2026-12-10", repaired.Due);
        Assert.Equal("NEEDS-ACTION", Task("s-sub").Status);
        Assert.Equal("dirty", repaired.LocalState);
    }

    [Fact]
    public void EndedOnPurposeKeepsTheCompletionAndStopsTheFlag()
    {
        Store.ConfirmSeriesEnded(Task("s").ItemId, s_now);

        StoredTask ended = Task("s");
        Assert.False(ended.SeriesCompletedEarly);
        Assert.Equal("COMPLETED", ended.Status);
        Assert.Equal("2026-12-03", ended.Due);
        Assert.Contains("RRULE:FREQ=WEEKLY;UNTIL=20261203", Raw("s"), StringComparison.Ordinal);
        Assert.Contains("COMPLETED:20261130T170000Z", Raw("s"), StringComparison.Ordinal);
        Assert.Equal("COMPLETED", Task("s-sub").Status);
    }

    [Fact]
    public void CompleteForeverEndsTheSeriesAndCanBeUndone()
    {
        long id = Task("open").ItemId;
        IReadOnlyList<ItemSnapshot> before = Store.Snapshot(id, withSubtasks: true);

        Store.CompleteForever(id, s_now);

        StoredTask ended = Task("open");
        Assert.Equal("COMPLETED", ended.Status);
        Assert.Equal("2026-12-03", ended.Due); // it didn't move on
        Assert.False(ended.SeriesCompletedEarly);
        Assert.False(ended.NeedsDoing);
        Assert.Equal("dirty", ended.LocalState);
        Assert.Contains("RRULE:FREQ=WEEKLY;UNTIL=20261203", Raw("open"), StringComparison.Ordinal);

        Store.RestoreEdits(before, s_now);

        Assert.Equal("NEEDS-ACTION", Task("open").Status);
        Assert.DoesNotContain("UNTIL", Raw("open"), StringComparison.Ordinal);
    }

    [Fact]
    public void UpgradingFlagsTasksStoredBeforeTheColumnExisted()
    {
        // Take the database back to schema 3, as an older Norn left it.
        Reopen("DROP TABLE conflict_copies; ALTER TABLE tasks DROP COLUMN completed_early; " +
            "ALTER TABLE tasks DROP COLUMN geo_lat; ALTER TABLE tasks DROP COLUMN geo_lon; ALTER TABLE tasks DROP COLUMN location; "
            + "DROP TABLE agent_activity_items; DROP TABLE agent_activity; DROP TABLE alarms; PRAGMA user_version = 3;");
        Assert.Equal(PimStore.LatestSchemaVersion, Store.SchemaVersion);
        Assert.Equal(3, Store.UpgradedFrom);
        Assert.True(Task("s").SeriesCompletedEarly);
        Assert.False(Task("f").SeriesCompletedEarly);
    }

    [Fact]
    public void TheParserFlagsTheSameWay()
    {
        Assert.True(IcsItemParser.Parse(Raw("s")).Task!.SeriesCompletedEarly);
        Assert.False(IcsItemParser.Parse(Raw("f")).Task!.SeriesCompletedEarly);
    }
}
