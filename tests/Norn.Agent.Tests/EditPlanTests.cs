using System.Text.Json;
using ModelContextProtocol.Client;
using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Agent.Tests;

/// <summary>Changing a plan once it's there: parents, repeats, reminders, notes added to, and reopening.</summary>
public sealed class EditPlanTests : IAsyncLifetime
{
    private static readonly DateTimeOffset s_later = HuginnSession.Now.AddMinutes(5);

    private readonly FakeConfirmer _confirmer = new();
    private HuginnSession _session = null!;

    public async ValueTask InitializeAsync() => _session = await HuginnSession.StartAsync(writable: true, _confirmer);

    public ValueTask DisposeAsync() => _session.DisposeAsync();

    private PimStore Store => _session.Store;

    private Task<JsonElement> GetAsync(string uid) => _session.ResultAsync("get_task", $$"""{"uid":"{{uid}}"}""");

    private async Task<string?> ParentAsync(string uid) =>
        (await GetAsync(uid)).GetProperty("parent") is { ValueKind: JsonValueKind.Object } parent ? parent.GetProperty("uid").GetString() : null;

    private async Task<string?[]> RemindersAsync(string uid) =>
        [.. (await GetAsync(uid)).GetProperty("reminders").EnumerateArray().Select(r => r.GetString())];

    private async Task<string> DoneAsync(string tool, string arguments) =>
        (await _session.ResultAsync(tool, arguments)).GetProperty("done").GetString()!;

    private void UndoLatest() => Store.UndoAgentActivity(Store.GetAgentActivity(1).Single().Id, s_later);

    // ---- Parents ----

    [Fact]
    public async Task PutsATaskUnderAnotherAndTakesItOutAgain()
    {
        Assert.Equal("Changed the parent of “Buy milk” (now under “Call Mom”)", await DoneAsync("update_task", """{"uid":"milk","parentUid":"mom"}"""));
        Assert.Equal("mom", await ParentAsync("milk"));
        Assert.Equal("Changed the title and parent of “Buy milk” (now “Buy oat milk” and at the top of Personal)",
            await DoneAsync("update_task", """{"uid":"milk","title":"Buy oat milk","parentUid":"none"}"""));
        Assert.Null(await ParentAsync("milk"));

        UndoLatest();
        Assert.Equal("mom", await ParentAsync("milk"));
    }

    [Fact]
    public async Task ATaskMovesWithItsSubtasks()
    {
        await DoneAsync("update_task", """{"uid":"taxes","parentUid":"mom"}""");
        Assert.Equal("mom", await ParentAsync("taxes"));
        Assert.Equal("taxes", await ParentAsync("receipts"));
    }

    [Theory]
    [InlineData("taxes", "taxes", "“File taxes” can't be its own parent.")]
    [InlineData("taxes", "receipts", "“Gather receipts for taxes” is under “File taxes”, so it can't be its parent.")]
    [InlineData("milk", "ship", "Move “Buy milk” there first, with move_task.")]
    [InlineData("milk", "nope", "There's no task with uid \"nope\".")]
    [InlineData("milk", " ", "parentUid can't be empty")]
    public async Task RefusesAParentThatCantBe(string uid, string parent, string expected)
    {
        string arguments = $$"""{"uid":"{{uid}}","parentUid":"{{parent}}"}""";
        Assert.Contains(expected, await _session.ErrorAsync("update_task", arguments), StringComparison.Ordinal);
        string several = arguments.Replace($"\"uid\":\"{uid}\"", $"\"uids\":[\"{uid}\",\"mom\"]", StringComparison.Ordinal);
        Assert.Contains(expected, await _session.ErrorAsync("update_tasks", several), StringComparison.Ordinal);
        Assert.Empty(_confirmer.Requests);
        Assert.Empty(Store.GetOutbox());
    }

    [Fact]
    public async Task PutsSeveralTasksUnderOneAfterAsking()
    {
        string done = await DoneAsync("update_tasks", """{"uids":["milk","review"],"parentUid":"mom","priority":"high"}""");
        Assert.Equal(
            "Test Agent wants to change these tasks:\n• Move under “Call Mom”\n• Priority high\nYou can undo it in Agent activity.",
            _confirmer.Requests.Single().Message);
        Assert.Equal("Changed the priority and parent of 2 tasks: “Buy milk” and “Weekly review”", done);
        Assert.Equal(["mom", "mom"], [await ParentAsync("milk"), await ParentAsync("review")]);

        await DoneAsync("update_tasks", """{"uids":["milk","review"],"parentUid":"none"}""");
        Assert.Contains("• Take out from under the parent task\n", _confirmer.Requests[1].Message, StringComparison.Ordinal);
        Assert.Null(await ParentAsync("milk"));

        UndoLatest();
        Assert.Equal("mom", await ParentAsync("review"));
    }

    // ---- Repeats ----

    [Fact]
    public async Task ChangesHowATaskRepeats()
    {
        Assert.Equal("Changed the repeat of “Weekly review”", await DoneAsync("update_task", """{"uid":"review","repeat":"FREQ=MONTHLY;BYDAY=-1FR"}"""));
        Assert.StartsWith("Every month on the last Fri", (await GetAsync("review")).GetProperty("repeat").GetString(), StringComparison.Ordinal);
        await DoneAsync("update_task", """{"uid":"review","repeat":"none"}""");
        Assert.Equal(JsonValueKind.Null, (await GetAsync("review")).GetProperty("repeat").ValueKind);
        Assert.Equal("2026-12-21", (await GetAsync("review")).GetProperty("due").GetString());
    }

    [Fact]
    public async Task ATaskWithNoDateGetsOneWhenItRepeats()
    {
        await DoneAsync("update_task", """{"uid":"mom","repeat":"FREQ=WEEKLY;BYDAY=TU","reminders":["1d"]}""");
        JsonElement mom = await GetAsync("mom");
        Assert.Equal("2026-12-22", mom.GetProperty("due").GetString()); // the first Tuesday from Saturday, Dec 19
        Assert.Equal(["1 day before due"], await RemindersAsync("mom"));
    }

    [Fact]
    public async Task KeepsRepeatingFromCompletionWhenTheRuleChanges()
    {
        Store.RecordLocalCreate(_session.PersonalId, "filter", TestIcs.Todo("filter", "Change the filter",
            "DTSTART;VALUE=DATE:20261220", "DUE;VALUE=DATE:20261220", "RRULE:FREQ=MONTHLY", "X-NORN-REPEAT-FROM:COMPLETION"));
        await DoneAsync("update_task", """{"uid":"filter","repeat":"FREQ=MONTHLY;INTERVAL=3"}""");
        Assert.Contains("X-NORN-REPEAT-FROM:COMPLETION", Store.FindItemsByUid("filter").Single().RawIcs, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"uid":"milk","repeat":"weekly"}""", "can't use the repeat rule \"weekly\"")]
    [InlineData("""{"uid":"milk","repeat":"FREQ=MONTHLY;BYMONTHDAY=1,15"}""", "can't change a task to repeat by")]
    [InlineData("""{"uid":"milk","repeat":"FREQ=DAILY","due":"none"}""", "due can't be none")]
    [InlineData("""{"uid":"old","repeat":"FREQ=DAILY"}""", "“Return library books” is completed; reopen it first, with reopen_task.")]
    public async Task RefusesARepeatThatCantBe(string arguments, string expected)
    {
        Assert.Contains(expected, await _session.ErrorAsync("update_task", arguments), StringComparison.Ordinal);
        Assert.Empty(Store.GetOutbox());
    }

    // ---- Reminders ----

    [Fact]
    public async Task ReplacesRemindersKeepingThoseNamed()
    {
        // As get_task words the one that's there, a new one, and a time of its own.
        Assert.Equal(["15 minutes before start"], await RemindersAsync("review"));
        await DoneAsync("update_task", """{"uid":"review","reminders":["15 minutes before start","2h","2026-12-20T18:00","2 hours before due"]}""");
        Assert.Equal(["15 minutes before start", "2 hours before due", "At 2026-12-20T18:00"], await RemindersAsync("review"));
        string raw = Store.FindItemsByUid("review").Single().RawIcs;
        Assert.Contains("DESCRIPTION:Review", raw, StringComparison.Ordinal); // the old one, as another app wrote it
        Assert.Contains("20261220T170000Z", raw, StringComparison.Ordinal); // 18:00 in Paris

        // What get_task says can be passed back.
        string all = string.Join("\",\"", await RemindersAsync("review"));
        await DoneAsync("update_task", $$"""{"uid":"review","reminders":["{{all}}"]}""");
        Assert.Equal(3, (await RemindersAsync("review")).Length);

        await DoneAsync("update_task", """{"uid":"review","reminders":[]}""");
        Assert.Empty(await RemindersAsync("review"));
    }

    [Fact]
    public async Task AddsTasksWithReminders()
    {
        string uid = (await _session.ResultAsync("create_task", """{"title":"Call the bank","start":"2026-12-28T09:00","reminders":["0m"]}"""))
            .GetProperty("task").GetProperty("uid").GetString()!;
        Assert.Equal(["At start time"], await RemindersAsync(uid));

        List<string> uids = HuginnSession.Uids(
            await _session.ResultAsync("create_tasks", """{"tasks":[{"title":"Renew the lease","due":"2027-01-15","reminders":["1w","1d"]}]}"""));
        Assert.EndsWith(" · 2 reminders", _confirmer.Requests.Single().Tasks.Single(), StringComparison.Ordinal);
        Assert.Equal(["1 week before due", "1 day before due"], await RemindersAsync(uids[0]));
    }

    [Theory]
    [InlineData("mom", "1d", "needs the task to have a due or start date")]
    [InlineData("milk", "1h before start", "needs the task to have a")]
    [InlineData("milk", "tomorrow", "can't use the reminder \"tomorrow\". Each is how long before")]
    [InlineData("milk", "2026-12-20", "can't use the reminder \"2026-12-20\"")]
    [InlineData("milk", "15m after due", "can't use the reminder")]
    [InlineData("milk", "15", "can't use the reminder")]
    public async Task RefusesAReminderThatCantBe(string uid, string reminder, string expected)
    {
        Assert.Contains(expected, await _session.ErrorAsync("update_task", $$"""{"uid":"{{uid}}","reminders":["{{reminder}}"]}"""), StringComparison.Ordinal);
        Assert.Empty(Store.GetOutbox());
    }

    // ---- Notes ----

    [Fact]
    public async Task AddsToTheNotes()
    {
        Assert.Equal("Changed the notes of “File taxes”", await DoneAsync("update_task", """{"uid":"taxes","appendNotes":"Done in PR 28\n"}"""));
        Assert.Equal("Use last year's folder\nDone in PR 28", (await GetAsync("taxes")).GetProperty("notes").GetString());
        await DoneAsync("update_task", """{"uid":"milk","appendNotes":"Oat"}""");
        Assert.Equal("Oat", (await GetAsync("milk")).GetProperty("notes").GetString());

        Assert.Contains("not both", await _session.ErrorAsync("update_task", """{"uid":"milk","notes":"A","appendNotes":"B"}"""), StringComparison.Ordinal);
        Assert.Contains("appendNotes is empty", await _session.ErrorAsync("update_task", """{"uid":"milk","appendNotes":" "}"""), StringComparison.Ordinal);
    }

    // ---- Reopening ----

    [Fact]
    public async Task ReopensACompletedTask()
    {
        Assert.Equal("Reopened “Return library books”", await DoneAsync("reopen_task", """{"uid":"old"}"""));
        JsonElement old = await GetAsync("old");
        Assert.Equal("open", old.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, old.GetProperty("completed").ValueKind);
        Assert.Contains("is already open", await _session.ErrorAsync("reopen_task", """{"uid":"old"}"""), StringComparison.Ordinal);

        UndoLatest();
        Assert.Equal("completed", (await GetAsync("old")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task OnlyTheUidIsRequired()
    {
        IList<McpClientTool> tools = await _session.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        JsonElement schema = tools.Single(t => t.Name == "update_task").JsonSchema;
        Assert.Equal(["uid"], schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.All(schema.GetProperty("properties").EnumerateObject(), p => Assert.True(p.Value.TryGetProperty("description", out _), p.Name));
    }
}
