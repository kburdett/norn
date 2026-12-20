using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;

namespace Norn.Sync.Tests.Fidelity;

/// <summary>An edit Norn makes to a task, and the properties it is allowed to change.</summary>
/// <param name="Name">Short name, used in test names.</param>
/// <param name="Properties">Properties the edit changes on the task itself.</param>
/// <param name="Apply">Applies the edit; returns false if it doesn't apply to this task.</param>
public sealed record TodoEdit(string Name, IReadOnlySet<string> Properties, Func<Todo, bool> Apply)
{
    public override string ToString() => Name;
}

/// <summary>
/// The kinds of edit Norn makes, applied straight to Ical.Net's model. When Norn's own edit
/// operations exist (M3), these should call them instead, so the tests cover the real code path.
/// </summary>
public static class TodoEdits
{
    /// <summary>Changed by every edit: Norn bumps SEQUENCE and stamps the time.</summary>
    public static IReadOnlySet<string> Bookkeeping { get; } = Set("SEQUENCE", "DTSTAMP", "LAST-MODIFIED");

    private static readonly CalDateTime s_now = new(2026, 11, 28, 12, 0, 0, "UTC");

    public static IReadOnlyList<TodoEdit> All { get; } =
    [
        new("rename", Set("SUMMARY"), todo =>
        {
            todo.Summary = (todo.Summary ?? "") + " (edited)";
            return true;
        }),
        new("complete", Set("STATUS", "COMPLETED", "PERCENT-COMPLETE"), todo =>
        {
            todo.Status = "COMPLETED";
            todo.Completed = s_now;
            todo.PercentComplete = 100;
            return true;
        }),
        new("reschedule", Set("DUE", "DTSTART"), todo =>
        {
            if (todo.Due is null) return false;
            todo.Due = todo.Due.AddDays(1);
            if (todo.DtStart is not null) todo.DtStart = todo.DtStart.AddDays(1);
            return true;
        }),
        new("reprioritize", Set("PRIORITY"), todo =>
        {
            todo.Priority = todo.Priority == 1 ? 5 : 1;
            return true;
        }),
        new("recategorize", Set("CATEGORIES"), todo =>
        {
            todo.Categories.Add("Norn-Edited");
            return true;
        }),
    ];

    public static TodoEdit Get(string name) => All.Single(e => e.Name == name);

    /// <summary>What Norn does to every task it edits.</summary>
    public static void ApplyBookkeeping(Todo todo)
    {
        ArgumentNullException.ThrowIfNull(todo);
        todo.Sequence++;
        todo.DtStamp = s_now;
        todo.LastModified = s_now;
    }

    private static HashSet<string> Set(params string[] names) => new(names, StringComparer.Ordinal);
}
