using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.Tests;

/// <summary>The settings page: what it saves, and what it says about accounts and syncing.</summary>
public sealed class SettingsTests : AppTestBase
{
    private readonly TestStartup _startup = new();

    protected override async ValueTask DisposeCoreAsync()
    {
        AppLog.SetVerbose(false); // for the whole process
        await base.DisposeCoreAsync();
    }

    private SettingsViewModel Page(AppSettings settings) => new(Store, Scheduler, settings, Huginn, _startup, Clock);

    [Fact]
    public async Task EveryChoiceTakesEffectAndIsSavedAtOnce()
    {
        string file = Path.Combine(Path.GetDirectoryName(Database)!, "settings.json");
        (AppSettings settings, _) = AppSettings.Load(file);
        async Task<AppSettings> SavedAsync()
        {
            await settings.WhenSavedAsync();
            return AppSettings.Load(file).Settings;
        }
        SettingsViewModel page = Page(settings);
        Assert.Equal((1, 0, true, 0, false, false, false),
            (page.IntervalIndex, page.MapIndex, page.CloseToTray, page.DefaultListIndex, page.VerboseLogging, page.StartWithWindows, page.AgentAccess));
        Assert.False(File.Exists(file)); // opening the page saves nothing

        page.IntervalIndex = 3;
        Assert.Equal(60, (await SavedAsync()).SyncIntervalMinutes);
        page.MapIndex = (int)MapProvider.Bing;
        Assert.Equal(MapProvider.Bing, (await SavedAsync()).MapProvider);
        page.CloseToTray = false;
        Assert.False((await SavedAsync()).CloseToTray);
        page.DefaultListIndex = 1;
        Assert.Equal(Work.Id, (await SavedAsync()).DefaultListId);
        page.VerboseLogging = true;
        Assert.True(AppLog.Verbose);
        Assert.True((await SavedAsync()).VerboseLogging);
        page.StartWithWindows = true;
        Assert.True(_startup.IsEnabled);
        page.AgentAccess = true;
        Assert.True(Huginn.IsRunning);
        AppSettings saved = await SavedAsync();
        Assert.True(saved.AgentAccess);

        SettingsViewModel again = Page(saved);
        Assert.Equal((3, (int)MapProvider.Bing, false, 1, true, true, true),
            (again.IntervalIndex, again.MapIndex, again.CloseToTray, again.DefaultListIndex, again.VerboseLogging, again.StartWithWindows, again.AgentAccess));

        page.AgentAccess = false;
        await UntilAsync(() => !Huginn.IsRunning, "agent access off");
        Assert.False((await SavedAsync()).AgentAccess);
    }

    [Fact]
    public void AnIntervalThePageDoesntOfferBecomesTheUsualOne()
    {
        Settings.SyncIntervalMinutes = 7; // edited by hand
        Assert.Equal(1, Page(Settings).IntervalIndex);
        Assert.Equal(15, Settings.SyncIntervalMinutes); // what the page shows is what happens
    }

    [Fact]
    public void APickerWithNothingSelectedChangesNothing()
    {
        Settings.SyncIntervalMinutes = 30;
        SettingsViewModel page = Page(Settings);
        page.IntervalIndex = -1;
        page.MapIndex = -1;
        page.DefaultListIndex = -1;
        Assert.Equal((30, MapProvider.Google, null), (Settings.SyncIntervalMinutes, Settings.MapProvider, Settings.DefaultListId));
    }

    [Fact]
    public void AnAccountSaysWhatItHoldsAndWhatWaits()
    {
        long id = AddTask(Inbox, "Report");
        Store.EditTask(id, raw => TaskEdits.Rename(raw, "Report v2", Clock.GetUtcNow()));
        AccountRowViewModel row = Assert.Single(Page(Settings).Accounts);
        Assert.Equal(("norn@cloud.example.com", "cloud.example.com", "https://cloud.example.com/", "norn"),
            (row.Name, row.Server, row.ServerUrl, row.UserName));
        Assert.Equal("2 lists · 1 change not synced", row.Summary);
        Assert.Equal(("Edit norn@cloud.example.com", "Remove norn@cloud.example.com", "Rebuild norn@cloud.example.com from server"),
            (row.EditName, row.RemoveName, row.RebuildName));
    }

    [Fact]
    public void ChangesWaitingSayHowTheyAreGoing()
    {
        SettingsViewModel page = Page(Settings);
        Assert.Equal((false, "Changes waiting to sync"), (page.HasOutbox, page.OutboxTitle));

        AddTask(Inbox, "Waiting");
        AddTask(Inbox, "Failing");
        AddTask(Work, "Gone");
        foreach (string title in new[] { "Waiting", "Failing", "Gone" })
            Store.EditTask(Stored(title).ItemId, raw => TaskEdits.SetPriority(raw, 1, Clock.GetUtcNow()));
        Store.RecordPushFailure(Store.GetPendingChanges(Inbox.Id, Clock.GetUtcNow()).Single(c => c.Uid == "Failing"), "The server is busy.", Clock.GetUtcNow());
        Store.MarkConflict(Assert.Single(Store.GetPendingChanges(Work.Id, Clock.GetUtcNow())), null, null, "It was deleted on the server.");
        page.Refresh();

        Assert.Equal((true, "Changes waiting to sync (3)"), (page.HasOutbox, page.OutboxTitle));
        Assert.Equal(
            [
                ("update · Inbox", "Waiting for the next sync"),
                ("update · Inbox · 1 failed attempt(s)", "The server is busy."),
                ("update · Work · conflict", "It was deleted on the server."),
            ],
            page.Outbox.Select(o => (o.Text, o.Detail)));
    }

    [Fact]
    public void TheHistoryOutlivesItsList()
    {
        Store.LogSync(Inbox.Id, Clock.GetUtcNow(), "ok", "1 added");
        Store.LogSync(null, Clock.GetUtcNow(), "error", null);
        SettingsViewModel page = Page(Settings);
        Assert.True(page.HasSyncLog);
        Assert.Collection(page.SyncLog,
            e =>
            {
                Assert.EndsWith(" · (removed list) · error", e.Text, StringComparison.Ordinal);
                Assert.Equal("", e.Detail);
            },
            e =>
            {
                Assert.EndsWith(" · Inbox · ok", e.Text, StringComparison.Ordinal);
                Assert.Equal("1 added", e.Detail);
            });
    }

    [Fact]
    public void ListsSayTheirAccountWhenThereAreSeveral()
    {
        long other = Store.UpsertAccount(new Uri("https://other.example.com/"), "norn", null, null).Id;
        Store.UpsertCollection(other, "/cal/elsewhere/", "Elsewhere", null, true, false, false);
        AddList("Shared", isReadOnly: true); // can't be the default
        Assert.Equal(["Elsewhere (norn@other.example.com)", "Inbox (norn@cloud.example.com)", "Work (norn@cloud.example.com)"],
            Page(Settings).DefaultLists.Select(l => l.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheDiagnosticReportHasNoTaskOrSignInDetails()
    {
        long account = Store.UpsertAccount(new Uri("https://other.example.com/dav/"), "alex.smith", null, null).Id;
        Store.SetCredentialReference(account, "kept-here");
        Credentials.Save("kept-here", "alex.smith", "a-secret");
        AddTask(Inbox, "Surprise party", "DESCRIPTION:Don't tell Sam");
        AddTask(Work, "Resignation letter");
        foreach (string title in new[] { "Surprise party", "Resignation letter" })
            Store.EditTask(Stored(title).ItemId, raw => TaskEdits.SetPriority(raw, 1, Clock.GetUtcNow()));
        Store.RecordPushFailure(Assert.Single(Store.GetPendingChanges(Inbox.Id, Clock.GetUtcNow())), "The server is busy.", Clock.GetUtcNow());
        Store.MarkConflict(Assert.Single(Store.GetPendingChanges(Work.Id, Clock.GetUtcNow())), null, null, "It was deleted on the server.");
        Store.LogSync(Inbox.Id, Clock.GetUtcNow(), "error", "503 from the server");

        string report = Page(Settings).DiagnosticReport();

        Assert.Contains("on cloud.example.com: 2 lists · 2 changes not synced", report, StringComparison.Ordinal);
        Assert.Contains("on other.example.com: 0 lists", report, StringComparison.Ordinal);
        Assert.Contains("Pending changes: 2 (2 update)", report, StringComparison.Ordinal);
        Assert.Contains("Conflicts: 1", report, StringComparison.Ordinal);
        Assert.Contains("update: The server is busy.", report, StringComparison.Ordinal);
        Assert.Contains("error 503 from the server", report, StringComparison.Ordinal);
        Assert.Contains("Sync every 15 min", report, StringComparison.Ordinal);
        Assert.Contains("AI agent access off", report, StringComparison.Ordinal);
        foreach (string secret in new[] { "Surprise", "Sam", "Resignation", "alex", "a-secret" })
            Assert.DoesNotContain(secret, report, StringComparison.OrdinalIgnoreCase);
    }
}
