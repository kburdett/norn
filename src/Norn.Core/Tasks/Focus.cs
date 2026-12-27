namespace Norn.Core.Tasks;

/// <summary>
/// The tasks picked to do next, whatever their dates (design: "Focus"). It's an ordinary category,
/// since iCalendar has no field for it, so it syncs, and other apps show it and can change it.
/// </summary>
public static class Focus
{
    public const string Category = "Focus";

    public static bool Is(string category) => Category.Equals(category, StringComparison.OrdinalIgnoreCase);
}
