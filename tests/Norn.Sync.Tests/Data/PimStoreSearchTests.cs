using Norn.Data;

namespace Norn.Sync.Tests.Data;

public sealed class PimStoreSearchTests : PimStoreTestBase
{
    public PimStoreSearchTests()
    {
        Pull(
            Item("bill", "Pay water bill", "DESCRIPTION:Before the 15th", "CATEGORIES:Household"),
            Item("cafe", "Meet Ana at the café", "DESCRIPTION:Bring the notebook"),
            Item("desc", "Errands", "DESCRIPTION:Buy water filters"),
            Item("tags", "Fix the gate", "CATEGORIES:Garden,Weekend"));
    }

    private static ItemFromServer Item(string uid, string summary, params string[] extra) =>
        new($"/cal/tasks/{uid}.ics", "\"1\"", TestIcs.Todo(uid, summary, extra));

    private List<string?> Search(string query) => Store.SearchTasks(query).Select(t => t.Uid).ToList();

    [Fact]
    public void FindsWordsInTitleDescriptionAndCategories()
    {
        Assert.Equal(["bill"], Search("bill"));
        Assert.Equal(["cafe"], Search("notebook"));
        Assert.Equal(["tags"], Search("weekend"));
    }

    [Fact]
    public void MatchesTheStartOfWords()
    {
        Assert.Equal(["bill"], Search("hous"));
        Assert.Contains("bill", Search("wat"));
    }

    [Fact]
    public void IgnoresCaseAndAccents()
    {
        Assert.Equal(["cafe"], Search("CAFE"));
        Assert.Equal(["cafe"], Search("café"));
    }

    [Fact]
    public void EveryWordMustMatch()
    {
        Assert.Equal(["bill"], Search("water bill"));
        Assert.Empty(Search("water gate"));
    }

    [Fact]
    public void TitleMatchesComeFirst()
    {
        // "water" is in bill's title and only in desc's description.
        Assert.Equal(["bill", "desc"], Search("water"));
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("bill\"")]
    [InlineData("AND")]
    [InlineData("water OR")]
    [InlineData("NEAR(water bill)")]
    [InlineData("(")]
    [InlineData("-water")]
    [InlineData("wat*")]
    [InlineData("summary:water")]
    [InlineData("^")]
    public void TypedOperatorsAndPunctuationNeverBreakTheQuery(string query)
    {
        _ = Store.SearchTasks(query); // must not throw
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"\"")]
    public void NothingToSearchForFindsNothing(string query)
    {
        Assert.Empty(Store.SearchTasks(query));
    }

    [Fact]
    public void TheIndexFollowsChangesAndDeletions()
    {
        Store.ApplyPull(List.Id,
            [new ItemFromServer("/cal/tasks/bill.ics", "\"2\"", TestIcs.Todo("bill", "Pay electricity bill"))],
            ["/cal/tasks/tags.ics"],
            new CollectionSyncState("t2", null));

        Assert.Equal(["bill"], Search("electricity"));
        Assert.DoesNotContain("bill", Search("water"));
        Assert.Empty(Search("gate"));
    }

    [Fact]
    public void ATaskDeletedLocallyIsNotFound()
    {
        Store.RecordLocalDelete(Assert.Single(Store.FindItemsByUid("tags")).Id);

        Assert.Empty(Search("gate"));
    }

    [Fact]
    public void ADatabaseFromBeforeSearchGetsItsTasksIndexedOnUpgrade()
    {
        // Roll the database back to schema 2 (no index), as the sync harness's database is.
        Reopen("""
            DROP TRIGGER tasks_fts_insert; DROP TRIGGER tasks_fts_delete; DROP TRIGGER tasks_fts_update;
            DROP TABLE tasks_fts;
            DROP TABLE conflict_copies;
            ALTER TABLE tasks DROP COLUMN completed_early;
            ALTER TABLE tasks DROP COLUMN geo_lat; ALTER TABLE tasks DROP COLUMN geo_lon; ALTER TABLE tasks DROP COLUMN location;
            DROP TABLE agent_activity_items; DROP TABLE agent_activity; DROP TABLE alarms; PRAGMA user_version = 2;
            """);

        Assert.Equal(PimStore.LatestSchemaVersion, Store.SchemaVersion);
        Assert.Equal(["bill"], Search("household"));
    }
}
