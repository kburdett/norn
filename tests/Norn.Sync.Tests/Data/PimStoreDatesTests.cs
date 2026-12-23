using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Dates in the store: their order, the user's day, and the ones older versions couldn't read.</summary>
public sealed class PimStoreDatesTests : PimStoreTestBase
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 8, 2, 30, 0, TimeSpan.Zero); // Dec 7, 9:30 pm in New York


    public PimStoreDatesTests()
    {
        Clock.SetUtcNow(s_now);
        Clock.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
    }

    private void Pull(params (string Uid, string[] Lines)[] items) =>
        Store.ApplyPull(List.Id, [.. items.Select(i => new ItemFromServer($"/cal/tasks/{i.Uid}.ics", "\"1\"", TestIcs.Todo(i.Uid, i.Uid, i.Lines)))],
            [], new CollectionSyncState("t1", null));

    private StoredTask Task(string uid) => Store.GetTasks().Single(t => t.Uid == uid);

    [Fact]
    public void TasksAreInTheOrderTheUserSeesThem()
    {
        Pull(("undated", []),
            ("day", ["DUE;VALUE=DATE:20261208"]),
            ("evening", ["DUE:20261209T020000Z"]), // Dec 8, 9 pm in New York
            ("noon", ["DUE:20261208T120000"]), // floating
            ("berlin", ["DUE;TZID=Europe/Berlin:20261208T160000"]), // 10 am
            ("next", ["DUE;VALUE=DATE:20261209"]),
            ("done", ["STATUS:COMPLETED", "DUE;VALUE=DATE:20261201"]));

        // On one day, timed tasks come before those due by its end.
        Assert.Equal(["berlin", "noon", "evening", "day", "next", "undated", "done"], Store.GetTasks().Select(t => t.Uid!));
    }

    [Fact]
    public void RepeatAfterCompletionCountsFromTheUsersDay()
    {
        Pull(("walk", ["DUE:20261208T020000Z", "RRULE:FREQ=DAILY", TaskRecurrence.RepeatFromProperty + ":COMPLETION"]));
        Store.CompleteTask(Task("walk").ItemId, Clock.GetLocalNow());
        Assert.Equal("2026-12-09T02:00:00Z", Task("walk").Due);
    }

    [Fact]
    public void UpgradingReadsDatesOlderVersionsCouldnt()
    {
        string[] lines = ["DTSTART;TZID=America/New_York:20261208T090000", "DURATION:PT1H"];
        Pull(("duration", lines), ("plain", ["DUE:20261208T120000"]));
        // As version 8 stored it.
        Reopen("UPDATE tasks SET due = NULL, due_tzid = NULL, due_utc = NULL WHERE summary = 'duration'; PRAGMA user_version = 8;");
        Assert.Equal(PimStore.LatestSchemaVersion, Store.SchemaVersion);
        Assert.Equal("2026-12-08T10:00:00", Task("duration").Due);
        Assert.Equal("2026-12-08T15:00:00Z", Task("duration").DueUtc);
        Assert.Equal("2026-12-08T12:00:00", Task("plain").Due);
    }
}
