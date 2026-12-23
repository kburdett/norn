namespace Norn.Core.Tasks;

/// <summary>A task's STATUS values, as iCalendar writes them (RFC 5545 3.8.1.11).</summary>
public static class TodoStatus
{
    public const string NeedsAction = "NEEDS-ACTION";

    public const string InProcess = "IN-PROCESS";

    public const string Completed = "COMPLETED";

    public const string Cancelled = "CANCELLED";

    /// <summary>Not completed or cancelled. A task without a status is open.</summary>
    public static bool IsOpen(string? status) => status is not (Completed or Cancelled);
}
