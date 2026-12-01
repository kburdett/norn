namespace Norn.Core.Tasks;

/// <summary>
/// Norn's four priority levels, numbered as the user sees them: 1 none, 2 low, 3 medium, 4 high
/// (Tasks.org's four levels, colored gray, blue, yellow, red). Quick add's p1–p4 use the same
/// numbers. On the wire they're RFC 5545 PRIORITY, where 1 is highest: none is 0 (absent),
/// low is 9, medium 5, high 1, and other values fall into bands (1–4 high, 5 medium, 6–9 low).
/// </summary>
public static class Priority
{
    public const int None = 1;
    public const int Low = 2;
    public const int Medium = 3;
    public const int High = 4;

    /// <summary>The level (1–4) of an RFC 5545 PRIORITY value.</summary>
    public static int Level(int? priority) => priority switch
    {
        >= 1 and <= 4 => High,
        5 => Medium,
        >= 6 and <= 9 => Low,
        _ => None,
    };

    /// <summary>The PRIORITY Norn writes for a level (null: none, so the property is removed).</summary>
    public static int? ToRfc(int level) => level switch
    {
        High => 1,
        Medium => 5,
        Low => 9,
        None => null,
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Priority levels are 1 (none) to 4 (high)."),
    };

    /// <summary>"High priority", "Medium priority", "Low priority", or "No priority".</summary>
    public static string Describe(int level) => level switch
    {
        High => "High priority",
        Medium => "Medium priority",
        Low => "Low priority",
        _ => "No priority",
    };
}
