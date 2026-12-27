using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;

namespace Norn.Agent;

/// <summary>A task list, as the agent sees it.</summary>
/// <param name="Id">Stable while the list exists; accepted wherever a list is named.</param>
public sealed record TaskListInfo(long Id, string Name, string Account, string? Color, bool ReadOnly, int OpenTasks);

/// <summary>A task in a list of results.</summary>
/// <param name="Due">Local time: <c>2026-12-18</c> (a date) or <c>2026-12-18T14:00</c> (a time).</param>
/// <param name="Start">As <paramref name="Due"/>.</param>
/// <param name="Priority">none, low, medium or high.</param>
/// <param name="Status">open, in-process, completed or cancelled.</param>
public sealed record TaskSummary(
    string Uid,
    string Title,
    string List,
    string? Due,
    string? Start,
    string Priority,
    string Status,
    bool Overdue,
    bool Repeats,
    IReadOnlyList<string> Categories,
    string? ParentUid);

/// <summary>Results, with the local date they were computed for.</summary>
/// <param name="Today">The user's local date, which "today" and "overdue" were judged against.</param>
/// <param name="Truncated">More tasks matched than were returned.</param>
public sealed record TaskResults(string Today, int Count, bool Truncated, IReadOnlyList<TaskSummary> Tasks);

/// <summary>A subtask or parent, by name.</summary>
public sealed record TaskLink(string Uid, string Title, string Status);

/// <summary>Everything about one task.</summary>
/// <param name="Repeat">The repeat rule in words, e.g. "Every week on Monday".</param>
/// <param name="Reminders">Each reminder in words, e.g. "1 day before due".</param>
/// <param name="Completed">When it was completed (UTC), if it was.</param>
/// <param name="PendingSync">Changed in Norn and not yet sent to the server.</param>
/// <param name="ReadOnly">The list is shared without write access.</param>
public sealed record TaskDetails(
    string Uid,
    string Title,
    string List,
    long ListId,
    string? Due,
    string? Start,
    string Priority,
    string Status,
    bool Overdue,
    string? Repeat,
    IReadOnlyList<string> Categories,
    string? Notes,
    IReadOnlyList<string> Reminders,
    string? Location,
    string? Coordinates,
    int? PercentComplete,
    string? Completed,
    TaskLink? Parent,
    IReadOnlyList<TaskLink> Subtasks,
    bool PendingSync,
    bool ReadOnly);

/// <summary>What a write tool did, and the task as it is now.</summary>
/// <param name="Done">The change, as Norn's agent activity lists it (where the user can undo it).</param>
public sealed record ChangeResult(string Done, TaskSummary Task);

/// <summary>What a change to several tasks did, in words, and the tasks as they are now (none after a delete).</summary>
public sealed record BulkResult(string Done, int Count, IReadOnlyList<TaskSummary> Tasks);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ChangeResult))]
[JsonSerializable(typeof(BulkResult))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(TaskToAdd[]))]
[JsonSerializable(typeof(TaskListInfo[]))]
[JsonSerializable(typeof(TaskResults))]
[JsonSerializable(typeof(TaskDetails))]
internal sealed partial class HuginnJsonContext : JsonSerializerContext;

/// <summary>The serializer options Huginn's tools and resources use.</summary>
internal static class HuginnJson
{
    /// <summary>
    /// The SDK's options with Huginn's types first. The relaxed encoder keeps apostrophes and
    /// accents as they are: results are embedded in JSON again, and escaping them twice costs
    /// the model tokens.
    /// </summary>
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.TypeInfoResolverChain.Insert(0, HuginnJsonContext.Default);
        options.MakeReadOnly();
        return options;
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options.GetTypeInfo<T>());
}
