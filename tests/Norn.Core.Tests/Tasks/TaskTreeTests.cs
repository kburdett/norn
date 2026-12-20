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
}
