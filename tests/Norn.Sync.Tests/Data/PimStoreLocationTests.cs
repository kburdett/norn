using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Tasks with a location: flagged for the list's pin, edited, and filled in on upgrade.</summary>
public sealed class PimStoreLocationTests : PimStoreTestBase
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 2, 12, 0, 0, TimeSpan.FromHours(-5));


    public PimStoreLocationTests()
    {
        Pull(
            Item("geo", "GEO:38.8977;-77.0365"),
            Item("place", "LOCATION:The office"),
            Item("none"));
    }

    private StoredTask Task(string uid) => Store.GetTasks(List.Id).Single(t => t.Uid == uid);

    [Fact]
    public void CoordinatesOrAPlaceNameCountAsALocation()
    {
        Assert.True(Task("geo").HasLocation);
        Assert.True(Task("place").HasLocation);
        Assert.False(Task("none").HasLocation);
    }

    [Fact]
    public void SettingAndRemovingCoordinatesUpdatesTheFlag()
    {
        Store.EditTask(Task("none").ItemId, raw => Norn.Core.Ics.TaskEdits.SetGeo(raw, new Norn.Core.Tasks.GeoPoint(1.5, 2.5), s_now));
        Assert.True(Task("none").HasLocation);
        Assert.Equal("dirty", Task("none").LocalState);

        Store.EditTask(Task("geo").ItemId, raw => Norn.Core.Ics.TaskEdits.SetGeo(raw, null, s_now));
        Assert.False(Task("geo").HasLocation);
    }

    [Fact]
    public void UpgradingFillsInLocationsStoredBeforeTheColumnsExisted()
    {
        // Take the database back to schema 5, as an older Norn left it.
        Reopen("""
            ALTER TABLE tasks DROP COLUMN geo_lat; ALTER TABLE tasks DROP COLUMN geo_lon; ALTER TABLE tasks DROP COLUMN location;
            DROP TABLE agent_activity_items; DROP TABLE agent_activity; DROP TABLE alarms; PRAGMA user_version = 5;
            """);
        Assert.Equal(PimStore.LatestSchemaVersion, Store.SchemaVersion);
        Assert.True(Task("geo").HasLocation);
        Assert.True(Task("place").HasLocation);
        Assert.False(Task("none").HasLocation);
    }
}
