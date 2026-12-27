using System.Text;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;
using Norn.Sync.CalDav;
using Norn.Sync.Tests.Fidelity;

namespace Norn.Compat.Tests;

public sealed class Baikal() : CompatTests(CompatServer.Baikal);

public sealed class Nextcloud() : CompatTests(CompatServer.Nextcloud);

public sealed class Radicale() : CompatTests(CompatServer.Radicale);

public sealed class Stalwart() : CompatTests(CompatServer.Stalwart);

/// <summary>
/// The compatibility matrix: what Norn's sync must do on every supported server. Each server is a
/// class, so they run side by side, and a result reads "Radicale.MovesATask".
/// Each test has two lists of its own, removed afterwards.
/// </summary>
public abstract class CompatTests(CompatServer server) : IAsyncLifetime
{
    private readonly OtherApp _otherApp = new(server);
    private readonly List<string> _lists = [];
    private readonly List<NornDevice> _devices = [];
    private string _home = "";
    private string _tasks = "";
    private string _other = "";

    public async ValueTask InitializeAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("NORN_COMPAT") == "1", "Needs the servers in tests/compat, and NORN_COMPAT=1.");

        CalDavDiscoveryResult found = await CalDavAccounts.TestAsync(
            server.Url, server.UserName, CompatServer.Password, cancellationToken: TestContext.Current.CancellationToken);
        _home = found.CalendarHomeUrl.AbsolutePath;
        _tasks = await NewListAsync("Tasks");
        _other = await NewListAsync("Other");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (NornDevice device in _devices) await device.DisposeAsync();
        foreach (string list in _lists) await _otherApp.DeleteAsync(list); // the next test's Norn would sync them too
        _otherApp.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Makes a list, and returns its path.</summary>
    private async Task<string> NewListAsync(string name)
    {
        string path = $"{_home}{name.ToLowerInvariant()}-{Guid.NewGuid():N}/";
        await _otherApp.CreateListAsync(path, name, "#0082C9");
        _lists.Add(path);
        return path;
    }

    private async Task<NornDevice> NewDeviceAsync()
    {
        NornDevice device = await NornDevice.AddAccountAsync(server);
        _devices.Add(device);
        await device.SyncCleanlyAsync();
        return device;
    }

    private string PathOf(string uid, string? list = null) => $"{list ?? _tasks}{uid}.ics";

    private Task PutAsync(string uid, string title, params string[] extra) => _otherApp.PutAsync(PathOf(uid), TestIcs.Todo(uid, title, extra));

    private async Task<string> ServerTextAsync(string uid, string? list = null) =>
        await _otherApp.GetAsync(PathOf(uid, list)) ?? throw new InvalidOperationException($"{uid} isn't on the server.");

    [Fact]
    public async Task FindsTheListsFromTheServerAddress()
    {
        NornDevice norn = await NewDeviceAsync();

        StoredCalendar list = norn.List(_tasks);

        Assert.Equal("Tasks", list.DisplayName);
        Assert.StartsWith("#0082C9", list.Color, StringComparison.OrdinalIgnoreCase);
        Assert.True(list.SupportsTasks);
        Assert.False(list.SupportsEvents);
        Assert.False(list.IsReadOnly);
        Assert.NotNull(list.SyncToken); // else every sync would list every task
    }

    [Fact]
    public async Task AWrongPasswordIsReportedAsOne()
    {
        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() => NornDevice.AddAccountAsync(server, "not-the-password"));

        Assert.True(ex.NeedsSignIn, ex.Message);
    }

    [Fact]
    public async Task DownloadsEverythingOnceThenAsksOnce()
    {
        int count = CalDavCalendarSync.MultigetBatchSize + 5;
        for (int i = 0; i < count; i++) await PutAsync($"task-{i}", $"Task {i}");

        NornDevice norn = await NewDeviceAsync();
        Assert.Equal(count, norn.Tasks(_tasks).Count);

        await norn.SyncCleanlyAsync();
        Assert.Single(norn.Requests);
    }

    [Fact]
    public async Task ANewTaskReachesOtherApps()
    {
        NornDevice norn = await NewDeviceAsync();
        norn.Add(_tasks, "new", "Smörgåsbord, 50% off; \"now\" \\ 🎉");

        await norn.SyncCleanlyAsync();

        NornDevice second = await NewDeviceAsync();
        Assert.Equal("Smörgåsbord, 50% off; \"now\" \\ 🎉", Assert.Single(second.Tasks(_tasks)).Summary);
        AssertNoDifference(norn.Item("new").RawIcs, await ServerTextAsync("new"));
        await AssertNothingLeftToSyncAsync(norn);
    }

    [Fact]
    public async Task EditsReachOtherApps()
    {
        await PutAsync("a", "A");
        NornDevice norn = await NewDeviceAsync();

        // Twice: the second edit relies on the ETag the server gave for the first.
        norn.Rename("a", "A2");
        await norn.SyncCleanlyAsync();
        norn.Edit("a", (ics, now) => TaskEdits.SetPriority(ics, 1, now));
        await norn.SyncCleanlyAsync();

        string text = await ServerTextAsync("a");
        Assert.Contains("SUMMARY:A2", text, StringComparison.Ordinal);
        Assert.Contains("PRIORITY:1", text, StringComparison.Ordinal);
        await AssertNothingLeftToSyncAsync(norn);
    }

    [Fact]
    public async Task CompletingARepeatingTaskMovesItOnEverywhere()
    {
        await PutAsync("daily", "Water plants", "DTSTART;VALUE=DATE:20261201", "DUE;VALUE=DATE:20261201", "RRULE:FREQ=DAILY;COUNT=5");
        NornDevice norn = await NewDeviceAsync();

        norn.Store.CompleteTask(norn.Item("daily").Id, new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        await norn.SyncCleanlyAsync();

        StoredTask task = Assert.Single((await NewDeviceAsync()).Tasks(_tasks));
        Assert.True(task.IsOpen);
        Assert.Equal("2026-12-02", task.Due);
        Assert.Contains("COUNT=4", task.RecurrenceRule, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompletingAndReopeningReachesOtherApps()
    {
        await PutAsync("a", "A");
        NornDevice norn = await NewDeviceAsync();

        norn.Store.CompleteTask(norn.Item("a").Id, DateTimeOffset.Now);
        await norn.SyncCleanlyAsync();
        Assert.Contains("STATUS:COMPLETED", await ServerTextAsync("a"), StringComparison.Ordinal);

        norn.Store.ReopenTask(norn.Item("a").Id, DateTimeOffset.Now);
        await norn.SyncCleanlyAsync();
        Assert.DoesNotContain("COMPLETED", await ServerTextAsync("a"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADeleteReachesOtherApps()
    {
        await PutAsync("a", "A");
        NornDevice norn = await NewDeviceAsync();

        norn.Store.DeleteTask(norn.Item("a").Id);
        await norn.SyncCleanlyAsync();

        Assert.Null(await _otherApp.GetAsync(PathOf("a")));
        await AssertNothingLeftToSyncAsync(norn);
    }

    [Fact]
    public async Task MovesATask()
    {
        // With its subtask, and back again: servers may refuse a UID they think they have already.
        await PutAsync("parent", "Parent");
        await PutAsync("child", "Child", "RELATED-TO:parent");
        NornDevice norn = await NewDeviceAsync();

        norn.Store.MoveTask(norn.Item("parent").Id, norn.List(_other).Id);
        await norn.SyncCleanlyAsync();
        Assert.Empty(norn.Tasks(_tasks));
        NornDevice second = await NewDeviceAsync();
        Assert.Empty(second.Tasks(_tasks));
        Assert.Equal(["Child", "Parent"], second.Titles(_other));

        norn.Store.MoveTask(norn.Item("parent").Id, norn.List(_tasks).Id);
        await norn.SyncCleanlyAsync();
        await second.SyncCleanlyAsync();
        Assert.Equal(["Child", "Parent"], second.Titles(_tasks));
        Assert.Empty(second.Tasks(_other));
        await AssertNothingLeftToSyncAsync(norn);
    }

    [Fact]
    public async Task OtherAppsChangesArriveWithoutListingEverything()
    {
        await PutAsync("edited", "Before");
        await PutAsync("deleted", "Deleted");
        await PutAsync("kept", "Kept");
        NornDevice norn = await NewDeviceAsync();

        await PutAsync("edited", "After");
        await PutAsync("added", "Added");
        await _otherApp.DeleteAsync(PathOf("deleted"));
        AccountSyncReport report = await norn.SyncCleanlyAsync();

        Assert.Equal(["Added", "After", "Kept"], norn.Titles(_tasks));
        PullReport pull = Assert.Single(report.Lists, l => l.Pull is { Listed: > 0 }).Pull!;
        Assert.Equal((PullMethod.Incremental, 2, 2), (pull.Method, pull.Listed, pull.Downloaded));
    }

    [Fact]
    public async Task ListsAddedAndRenamedElsewhereArrive()
    {
        NornDevice norn = await NewDeviceAsync();

        await _otherApp.RenameListAsync(_tasks, "Renamed");
        string added = await NewListAsync("Added");
        await _otherApp.PutAsync(PathOf("a", added), TestIcs.Todo("a", "A"));
        await norn.SyncCleanlyAsync();

        Assert.Equal("Renamed", norn.List(_tasks).DisplayName);
        Assert.Equal(["A"], norn.Titles(added));
    }

    [Fact]
    public async Task ListsMadeAndChangedInNornReachOtherApps()
    {
        NornDevice norn = await NewDeviceAsync();
        string path = await norn.CreateListAsync("Smörgåsbord & more", "#1E88E5");
        _lists.Add(path);
        norn.Add(path, "a", "A");
        await norn.SyncCleanlyAsync();

        NornDevice second = await NewDeviceAsync();
        StoredCalendar list = second.List(path);
        Assert.Equal(("Smörgåsbord & more", true, false), (list.DisplayName, list.SupportsTasks, list.SupportsEvents));
        Assert.StartsWith("#1E88E5", list.Color, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["A"], second.Titles(path));

        await norn.UpdateListAsync(path, "Renamed", "#43A047");
        await second.SyncCleanlyAsync();
        await norn.SyncCleanlyAsync(); // and it's what the server says, too
        foreach (NornDevice device in new[] { norn, second })
        {
            Assert.Equal("Renamed", device.List(path).DisplayName);
            Assert.StartsWith("#43A047", device.List(path).Color, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(["A"], device.Titles(path));
        }
    }

    [Fact]
    public async Task AListDeletedInNornIsGoneEverywhere()
    {
        string path = await NewListAsync("Going");
        await _otherApp.PutAsync(PathOf("a", path), TestIcs.Todo("a", "A"));
        NornDevice norn = await NewDeviceAsync(), second = await NewDeviceAsync();

        await norn.DeleteListAsync(path, knownTasks: 1);
        _lists.Remove(path);

        Assert.False(await _otherApp.HasListAsync(path));
        await second.SyncCleanlyAsync();
        foreach (NornDevice device in new[] { norn, second })
        {
            Assert.DoesNotContain(device.Store.GetTaskLists(), l => l.Name == "Going");
            Assert.Empty(device.Store.FindItemsByUid("a"));
        }
        await AssertNothingLeftToSyncAsync(norn);
    }

    /// <summary>A server may keep a deleted list for a while, and even take tasks for it (Nextcloud).</summary>
    [Fact]
    public async Task AChangeInAListDeletedElsewhereIsntLost()
    {
        string path = await NewListAsync("Going");
        NornDevice norn = await NewDeviceAsync();
        await _otherApp.DeleteAsync(path);
        _lists.Remove(path);
        norn.Add(path, "new", "New");

        AccountSyncReport report = await norn.SyncAsync(allowErrors: true);
        Assert.Contains("no longer on the server", report.Lists.Single(l => l.Name == "Going").Error, StringComparison.Ordinal);

        norn.Store.MoveTask(norn.Item("new").Id, norn.List(_tasks).Id);
        await norn.SyncCleanlyAsync();
        Assert.DoesNotContain(norn.Store.GetTaskLists(), l => l.Name == "Going");
        Assert.Contains("SUMMARY:New", await ServerTextAsync("new"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AListWithEventsIsNotDeleted()
    {
        string path = await _otherApp.CreateCalendarAsync($"{_home}both-{Guid.NewGuid():N}/", "Both");
        _lists.Add(path);
        await _otherApp.PutAsync(PathOf("event", path), """
            BEGIN:VCALENDAR
            VERSION:2.0
            PRODID:-//Test//EN
            BEGIN:VEVENT
            UID:event
            DTSTAMP:20261201T120000Z
            DTSTART:20261210T120000Z
            DTEND:20261210T130000Z
            SUMMARY:Lunch
            END:VEVENT
            END:VCALENDAR

            """.ReplaceLineEndings("\r\n"));
        NornDevice norn = await NewDeviceAsync();

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() => norn.DeleteListAsync(path, knownTasks: 0));

        Assert.Contains("also a calendar", ex.Message, StringComparison.Ordinal);
        Assert.NotNull(await _otherApp.GetAsync(PathOf("event", path)));
    }

    [Fact]
    public async Task EditsOnBothSidesAreMerged()
    {
        await PutAsync("a", "A");
        NornDevice norn = await NewDeviceAsync();

        norn.Rename("a", "Norn's title");
        await PutAsync("a", "A", "PRIORITY:1");
        AccountSyncReport report = await norn.SyncCleanlyAsync();

        Assert.Equal(1, report.Lists.Sum(l => l.Push!.Merged));
        Assert.Equal(0, report.Lists.Sum(l => l.Push!.KeptAside));
        string text = await ServerTextAsync("a");
        Assert.Contains("SUMMARY:Norn's title", text, StringComparison.Ordinal);
        Assert.Contains("PRIORITY:1", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSameFieldEditedOnBothSidesKeepsBothValues()
    {
        await PutAsync("a", "A");
        NornDevice norn = await NewDeviceAsync();

        norn.Rename("a", "Norn's title");
        await PutAsync("a", "Other title");
        AccountSyncReport report = await norn.SyncCleanlyAsync();

        Assert.Equal(1, report.Lists.Sum(l => l.Push!.KeptAside));
        Assert.Contains("SUMMARY:Other title", await ServerTextAsync("a"), StringComparison.Ordinal);
        Assert.NotNull(norn.Store.GetConflictCopy(norn.Item("a").Id));
    }

    [Fact]
    public async Task AnEditOfATaskDeletedElsewhereWaitsForTheUser()
    {
        await PutAsync("a", "A");
        NornDevice norn = await NewDeviceAsync();

        norn.Rename("a", "Edited");
        await _otherApp.DeleteAsync(PathOf("a"));
        AccountSyncReport report = await norn.SyncAsync();

        Assert.Equal((0, 1), (report.Failures, report.Conflicts));
        Assert.Equal("Edited", Assert.Single(norn.Tasks(_tasks)).Summary);
        Assert.Null(await _otherApp.GetAsync(PathOf("a")));
    }

    [Fact]
    public async Task ADeleteNeverRemovesAnEditItHasNotSeen()
    {
        await PutAsync("edited", "Before");
        await PutAsync("gone", "Gone");
        NornDevice norn = await NewDeviceAsync();

        norn.Store.DeleteTask(norn.Item("edited").Id);
        norn.Store.DeleteTask(norn.Item("gone").Id);
        await PutAsync("edited", "After");
        await _otherApp.DeleteAsync(PathOf("gone"));
        AccountSyncReport report = await norn.SyncAsync();

        Assert.Equal((0, 1), (report.Failures, report.Conflicts));
        Assert.Contains("SUMMARY:After", await ServerTextAsync("edited"), StringComparison.Ordinal);
        Assert.Empty(norn.Store.FindItemsByUid("gone"));
    }

    /// <summary>Other apps name their files as they like, and servers write the same name differently.</summary>
    [Fact]
    public async Task FileNamesFromOtherAppsWork()
    {
        string[] names = ["someone%40example.com", "two%20words", "%C3%A9t%C3%A9", "%7Bguid%7D", "a%2Bb"];
        for (int i = 0; i < names.Length; i++) await _otherApp.PutAsync(PathOf(names[i]), TestIcs.Todo($"uid-{i}", $"Task {i}"));
        NornDevice norn = await NewDeviceAsync();
        Assert.Equal(names.Length, norn.Tasks(_tasks).Count);

        for (int i = 0; i < names.Length; i++) norn.Rename($"uid-{i}", $"Edited {i}");
        await norn.SyncCleanlyAsync();
        foreach (string name in names) Assert.Contains("SUMMARY:Edited", await ServerTextAsync(name), StringComparison.Ordinal);
        await AssertNothingLeftToSyncAsync(norn);

        for (int i = 0; i < names.Length; i++) norn.Store.MoveTask(norn.Item($"uid-{i}").Id, norn.List(_other).Id);
        await norn.SyncCleanlyAsync();
        await AssertNothingLeftToSyncAsync(norn);
        Assert.Equal(names.Length, norn.Tasks(_other).Count);

        for (int i = 0; i < names.Length; i++) norn.Store.DeleteTask(norn.Item($"uid-{i}").Id);
        await norn.SyncCleanlyAsync();
        foreach (string name in names) Assert.Null(await _otherApp.GetAsync(PathOf(name, _other)));
    }

    /// <summary>
    /// A server restored from a backup is behind the token Norn has. Some answer "nothing changed"
    /// to that until they catch up, which could be never.
    /// </summary>
    [Fact]
    public async Task CatchesUpWithAServerRestoredFromABackup()
    {
        await PutAsync("deleted", "Deleted");
        await PutAsync("edited", "Before");
        NornDevice norn = await NewDeviceAsync();

        await _otherApp.DeleteAsync(PathOf("deleted"));
        await PutAsync("edited", "After");
        norn.Store.ApplyPull(norn.List(_tasks).Id, [], [], new CollectionSyncState(server.TokenAhead, null));
        await norn.SyncCleanlyAsync();

        Assert.Equal(["After"], norn.Titles(_tasks));
        await AssertNothingLeftToSyncAsync(norn);
    }

    /// <summary>A task too big for the server is a failure that says so, not a conflict to resolve.</summary>
    [Fact]
    public async Task ATaskTooBigForTheServerSaysSo()
    {
        await PutAsync("edited", "Small");
        NornDevice norn = await NewDeviceAsync();
        string notes = string.Concat(Enumerable.Repeat("Far too many notes. ", 30_000));

        norn.Edit("edited", (ics, now) => TaskEdits.SetDescription(ics, notes, now));
        norn.Add(_tasks, "new", "New");
        norn.Edit("new", (ics, now) => TaskEdits.SetDescription(ics, notes, now));
        if (server.MaxTaskBytes is null)
        {
            await norn.SyncCleanlyAsync();
            return;
        }
        AccountSyncReport report = await norn.SyncAsync();

        Assert.Equal(0, report.Conflicts);
        Assert.True(Encoding.UTF8.GetByteCount(norn.Item("new").RawIcs) > server.MaxTaskBytes);
        Assert.Equal(2, report.Failures);
        Assert.All(norn.Store.GetOutbox(), o => Assert.Contains("too big", o.LastError, StringComparison.Ordinal));
        Assert.Contains("SUMMARY:Small", await ServerTextAsync("edited"), StringComparison.Ordinal);
    }

    public static TheoryData<string> TaskFiles() => [.. TaskFile.All.Select(f => f.Name)];

    /// <summary>
    /// Real tasks from Tasks.org, Thunderbird and Nextcloud: stored by the server, pulled, edited and
    /// pushed by Norn, and pulled by another Norn, with nothing changed but the edit.
    /// </summary>
    [Theory]
    [MemberData(nameof(TaskFiles))]
    public async Task KeepsWhatOtherAppsWrote(string file)
    {
        IReadOnlyDictionary<string, string> tasks = TaskFile.All.Single(f => f.Name == file).Tasks;
        foreach ((string uid, string ics) in tasks) await _otherApp.PutAsync(PathOf(Uri.EscapeDataString(uid)), ics);

        NornDevice norn = await NewDeviceAsync();
        List<string> changes = [];
        foreach ((string uid, string ics) in tasks) changes.AddRange(Changes(ics, norn.Item(uid).RawIcs));

        foreach (string uid in tasks.Keys) norn.Rename(uid, "Renamed by Norn");
        await norn.SyncCleanlyAsync();
        NornDevice second = await NewDeviceAsync();
        foreach ((string uid, string ics) in tasks)
        {
            Assert.Equal("Renamed by Norn", second.TitleOf(uid));
            changes.AddRange(Changes(ics, second.Item(uid).RawIcs)
                .Except(KnownLosses.For(file), StringComparer.Ordinal)
                .Where(c => !s_changedByAnEdit.Any(p => c.Contains($" {p}", StringComparison.Ordinal))));
        }

        if (server.AddsMissingTimeZones)
            changes.RemoveAll(c => c.Contains("/VTIMEZONE[", StringComparison.Ordinal) && c.Contains("  + ", StringComparison.Ordinal));
        AssertNoDifference(changes);
        await AssertNothingLeftToSyncAsync(norn);
    }

    /// <summary>The renamed title, and the revision properties every edit updates.</summary>
    private static readonly string[] s_changedByAnEdit = ["SUMMARY", "LAST-MODIFIED", "DTSTAMP", "SEQUENCE", "PRODID"];

    private static IEnumerable<string> Changes(string before, string after) => IcsComparer.Compare(before, after).Select(d => d.ToString());

    private static void AssertNoDifference(string expected, string actual) => AssertNoDifference(Changes(expected, actual));

    /// <summary>Lists them all in full: that's what there is to go on.</summary>
    private static void AssertNoDifference(IEnumerable<string> changes)
    {
        string all = string.Join('\n', changes.Distinct(StringComparer.Ordinal));
        if (all.Length > 0) Assert.Fail(all);
    }

    /// <summary>Norn has nothing to push, and its own changes don't come back as news.</summary>
    private static async Task AssertNothingLeftToSyncAsync(NornDevice norn)
    {
        AccountSyncReport report = await norn.SyncCleanlyAsync();
        Assert.All(report.Lists, l => Assert.Equal((0, 0, 0), (l.Pull!.Downloaded, l.Pull.Applied.Added, l.Pull.Applied.Deleted)));
    }
}
