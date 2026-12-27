using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Norn.Agent;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Data;
using Norn.Sync;
using Norn.Sync.CalDav;

namespace Norn.App.Tests;

/// <summary>
/// The app without its window: a main view model on a real database (in its own temporary folder),
/// with one account and two lists, "Inbox" and "Work". What syncs is up to the test. It's noon on
/// Wednesday, December 2, 2026, in UTC.
/// </summary>
public abstract class AppTestBase : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("norn-app-tests-").FullName;
    private readonly TestUiThread _ui;

    protected AppTestBase()
    {
        _ui = new TestUiThread(Clock);
        Store = PimStore.Open(Database, Clock);
        AccountId = Store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null).Id;
        Inbox = AddList("Inbox");
        Work = AddList("Work");
        Credentials = new TestCredentials();
        Accounts = new AccountsService(Database, Credentials, Clock, () => Server ?? CalDavClient.CreateDefaultHandler());
        Scheduler = new SyncScheduler<SyncSummary>(
            (_, cancellationToken) => Sync(cancellationToken), summary => summary.Succeeded, () => IsOnline, Clock, SyncSchedule.Default);
        Huginn = new Huginn(Database, "norn-app-tests-" + Guid.NewGuid().ToString("N"), Clock);
    }

    protected FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

    protected string Database => Path.Combine(_folder, "pim.db");

    /// <summary>The UI thread's connection; also how a test changes the store as a sync would.</summary>
    protected PimStore Store { get; }

    protected long AccountId { get; }

    protected StoredCalendar Inbox { get; }

    protected StoredCalendar Work { get; }

    private protected TestCredentials Credentials { get; }

    /// <summary>The server the accounts are on, for a test that needs one.</summary>
    private protected HttpMessageHandler? Server { get; set; }

    protected AccountsService Accounts { get; }

    protected SyncScheduler<SyncSummary> Scheduler { get; }

    protected Huginn Huginn { get; }

    protected AppSettings Settings { get; } = new();

    protected bool IsOnline { get; set; } = true;

    /// <summary>What a sync does: nothing, unless the test says otherwise.</summary>
    protected Func<CancellationToken, Task<SyncSummary>> Sync { get; set; } = _ => Task.FromResult(new SyncSummary([], []));

    private protected IUiThread Ui => _ui;

    private protected StoreReader NewReader() => new(Database, Clock);

    public virtual ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await DisposeCoreAsync();
        GC.SuppressFinalize(this);
    }

    protected virtual async ValueTask DisposeCoreAsync()
    {
        await Huginn.DisposeAsync();
        await Scheduler.DisposeAsync();
        await Accounts.DisposeAsync();
        _ui.Dispose();
        Store.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    /// <summary>Runs a test on the UI thread.</summary>
    protected Task OnUiAsync(Func<Task> test) => _ui.RunAsync(test);

    /// <summary>Runs a test on the UI thread with the main view model, once it has read the store.</summary>
    protected Task WithMainAsync(Func<MainViewModel, Task> test) => _ui.RunAsync(async () =>
    {
        await using MainViewModel main = new(Store, NewReader(), Accounts, Scheduler, Settings, _ui, Clock,
            () => new SettingsViewModel(Store, Scheduler, Settings, Huginn, new TestStartup(), Clock));
        await main.LoadAsync();
        await test(main);
    });

    /// <summary>Reads the current view again, as the window does whenever the lists changed.</summary>
    protected static Task RefreshAsync(MainViewModel main)
    {
        ArgumentNullException.ThrowIfNull(main);
        return main.ShowAsync(main.CurrentView!);
    }

    /// <summary>Waits for something that happens on its own, such as a reload after a sync.</summary>
    protected static async Task UntilAsync(Func<bool> condition, string what)
    {
        long started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(20)) Assert.Fail($"Waited 20 seconds, but not: {what}.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    protected StoredCalendar AddList(string name, bool isReadOnly = false) =>
        Store.UpsertCollection(AccountId, $"/cal/{name.ToLowerInvariant()}/", name, null, true, false, isReadOnly);

    /// <summary>Puts a task in a list, as a sync would.</summary>
    /// <returns>Its item ID.</returns>
    protected long AddTask(StoredCalendar list, string title, params string[] extra)
    {
        ArgumentNullException.ThrowIfNull(list);
        string uid = title.Replace(' ', '-');
        Store.ApplyPull(list.Id,
            [new ItemFromServer($"{list.Href}{uid}.ics", "\"1\"", TestIcs.Todo(uid, title, extra))],
            [], new CollectionSyncState("t1", null));
        return Store.FindItemsByUid(uid).Single().Id;
    }

    /// <summary>A task as the store has it now.</summary>
    protected StoredTask Stored(string title) => Store.GetTasks().Single(t => t.Summary == title);

    protected static TaskRowViewModel Row(MainViewModel main, string title)
    {
        ArgumentNullException.ThrowIfNull(main);
        return main.Tasks.OfType<TaskRowViewModel>().Single(r => r.Title == title);
    }

    protected static IEnumerable<string> Titles(MainViewModel main)
    {
        ArgumentNullException.ThrowIfNull(main);
        return main.Tasks.OfType<TaskRowViewModel>().Select(r => r.Title);
    }
}

/// <summary>Passwords, in memory.</summary>
internal sealed class TestCredentials : ICredentialStore
{
    public Dictionary<(string Reference, string UserName), string> Saved { get; } = [];

    /// <summary>Saving and deleting fail, as when Credential Manager is locked.</summary>
    public bool Fails { get; set; }

    public void Save(string reference, string userName, string password)
    {
        ThrowIfFailing();
        Saved[(reference, userName)] = password;
    }

    public string? GetPassword(string reference, string userName) => Saved.GetValueOrDefault((reference, userName));

    public void Delete(string reference, string userName)
    {
        ThrowIfFailing();
        Saved.Remove((reference, userName));
    }

    private void ThrowIfFailing()
    {
        if (Fails) throw new CredentialStoreException("Credential Manager is locked.");
    }
}

internal sealed class TestStartup : IStartupRegistration
{
    public bool IsEnabled { get; private set; }

    public bool TurnOn(bool enabled)
    {
        IsEnabled = enabled;
        return true;
    }
}
