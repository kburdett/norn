using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public class TaskTreeTests
{
    private sealed record T(string Uid, string? Parent = null);

    private static List<string> Ordered(params T[] items) =>
        TaskTree.Flatten(items, t => t.Uid, t => t.Parent).Select(x => $"{new string('-', x.Depth)}{x.Item.Uid}").ToList();

    [Fact]
    public void SubtasksFollowTheirParentOneLevelDeeper()
    {
        Assert.Equal(["g", "-h", "a"], Ordered(new("h", "g"), new("g"), new("a")));
    }

    [Fact]
    public void KeepsInputOrderAmongSiblingsAndNests()
    {
        Assert.Equal(["p", "-c1", "--gc", "-c2", "q"],
            Ordered(new("p"), new("c1", "p"), new("q"), new("c2", "p"), new("gc", "c1")));
    }

    [Fact]
    public void SubtaskWhoseParentIsElsewhereIsTopLevel()
    {
        Assert.Equal(["h", "a"], Ordered(new("h", "not-in-this-list"), new("a")));
    }

    [Fact]
    public void ACycleIsShownOnceNotLost()
    {
        List<string> result = Ordered(new("x", "y"), new("y", "x"));
        Assert.Equal(2, result.Count);
        Assert.Contains("x", result.Select(r => r.TrimStart('-')));
        Assert.Contains("y", result.Select(r => r.TrimStart('-')));
    }

    [Theory]
    [InlineData("", "p+4 -c1+1 --gc+0 -c2+1 --gd+0 q+0")]
    [InlineData("c1", "p+4 -c1>1 -c2+1 --gd+0 q+0")]
    [InlineData("p", "p>4 q+0")]
    [InlineData("p c1", "p>4 q+0")] // c1 stays collapsed for when p is opened again
    [InlineData("q gc", "p+4 -c1+1 --gc+0 -c2+1 --gd+0 q+0")] // nothing under them to hide
    public void ACollapsedTaskHidesEverythingUnderIt(string collapsed, string expected)
    {
        T[] items = [new("p"), new("c1", "p"), new("gc", "c1"), new("c2", "p"), new("gd", "c2"), new("q")];
        string[] hidden = collapsed.Split(' ');
        IReadOnlyList<TreeRow<T>> rows = TaskTree.Collapse(TaskTree.Flatten(items, t => t.Uid, t => t.Parent), t => hidden.Contains(t.Uid));
        Assert.Equal(expected, string.Join(' ', rows.Select(r => $"{new string('-', r.Depth)}{r.Item.Uid}{(r.IsCollapsed ? '>' : '+')}{r.Subtasks}")));
    }

    [Theory]
    [InlineData("", "p: c1:p gc:p c2: gd: q:")] // p's line ends at c2, not at gd below it
    [InlineData("c1 c2", "p: c1:p c2: q:")]
    [InlineData("p", "p: q:")]
    public void AParentsLineEndsAtItsLastSubtask(string collapsed, string expected)
    {
        T[] items = [new("p"), new("c1", "p"), new("gc", "c1"), new("c2", "p"), new("gd", "c2"), new("q")];
        Assert.Equal(expected, Lines(items, collapsed.Split(' ')));
    }

    [Fact]
    public void EachLevelHasItsOwnLine()
    {
        T[] items = [new("p"), new("c", "p"), new("g1", "c"), new("g2", "c"), new("d", "p"), new("q"), new("r", "q")];
        Assert.Equal("p: c:p g1:pc g2:p d: q: r:", Lines(items, []));
    }

    [Fact]
    public void VeryDeepTasksDoWithoutLines()
    {
        T[] items = [.. Enumerable.Range(0, 70).Select(i => new T($"t{i}", i == 0 ? null : $"t{i - 1}")), new("last", "t0")];
        IReadOnlyList<TreeRow<T>> rows = TaskTree.Collapse(TaskTree.Flatten(items, t => t.Uid, t => t.Parent), _ => false);
        Assert.All(rows.Skip(1).SkipLast(1), r => Assert.Equal(1UL, r.LinesBelow));
        Assert.Equal((0UL, 0UL), (rows[0].LinesBelow, rows[^1].LinesBelow));
    }

    /// <summary>Each row, with the tasks above it whose line goes on past it.</summary>
    private static string Lines(T[] items, string[] collapsed)
    {
        List<string> above = [];
        List<string> shown = [];
        foreach (TreeRow<T> row in TaskTree.Collapse(TaskTree.Flatten(items, t => t.Uid, t => t.Parent), t => collapsed.Contains(t.Uid)))
        {
            above.RemoveRange(row.Depth, above.Count - row.Depth);
            shown.Add($"{row.Item.Uid}:{string.Concat(above.Where((_, level) => (row.LinesBelow & (1UL << level)) != 0))}");
            above.Add(row.Item.Uid);
        }
        return string.Join(' ', shown);
    }
}
