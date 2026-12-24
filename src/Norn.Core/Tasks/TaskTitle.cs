namespace Norn.Core.Tasks;

/// <summary>A task's title as Norn shows it.</summary>
public static class TaskTitle
{
    /// <summary>The title, or "(no title)" if there isn't one, or it's blank.</summary>
    public static string Of(string? summary) => string.IsNullOrWhiteSpace(summary) ? "(no title)" : summary;
}
