namespace Norn.App.ViewModels;

/// <summary>A color to choose for a list, with the name that screen readers and the tooltip say.</summary>
/// <param name="Value">Such as <c>#1E88E5</c>; what the server has, for a color that isn't one of Norn's.</param>
public sealed record ListColorChoice(string Name, string Value);

/// <summary>The colors Norn offers for lists (design: "Managing lists").</summary>
public static class ListColors
{
    public static IReadOnlyList<ListColorChoice> All { get; } = new ListColorChoice[]
    {
        new("Blue", "#1E88E5"),
        new("Teal", "#00897B"),
        new("Green", "#43A047"),
        new("Yellow", "#FDD835"),
        new("Orange", "#FB8C00"),
        new("Red", "#E53935"),
        new("Pink", "#D81B60"),
        new("Purple", "#8E24AA"),
        new("Brown", "#6D4C41"),
        new("Gray", "#757575"),
    };

    /// <summary>The choices for a list with <paramref name="color"/>: Norn's, after its own if that isn't one of them.</summary>
    /// <param name="color">As the server has it; empty if it has none.</param>
    /// <returns>The choices, and the index of its color; -1 if it has none.</returns>
    public static (IReadOnlyList<ListColorChoice> Choices, int Selected) For(string color)
    {
        ArgumentNullException.ThrowIfNull(color);
        if (color.Length == 0) return (All, -1);
        for (int i = 0; i < All.Count; i++)
        {
            string value = All[i].Value;
            // Some servers and apps add how opaque it is.
            if (color.Equals(value, StringComparison.OrdinalIgnoreCase) || color.Equals(value + "FF", StringComparison.OrdinalIgnoreCase)) return (All, i);
        }
        return (All.Prepend(new ListColorChoice("Current color", color)).ToList(), 0);
    }

    /// <summary>The color to suggest for a new list: the first that none of the others has.</summary>
    public static int Suggest(IEnumerable<string> used)
    {
        HashSet<int> taken = used.Select(c => For(c)).Where(f => ReferenceEquals(f.Choices, All)).Select(f => f.Selected).ToHashSet();
        return Math.Max(0, Enumerable.Range(0, All.Count).FirstOrDefault(i => !taken.Contains(i), -1));
    }
}
