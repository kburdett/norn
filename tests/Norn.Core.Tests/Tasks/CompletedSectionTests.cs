using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

/// <summary>Splitting a list into open and completed sections, and what "Delete completed" removes.</summary>
public class CompletedSectionTests
{
    private sealed record T(string Uid, string? Parent, bool Done, string? CompletedAt = null);

    private static CompletedSplit<T> Split(params T[] items) =>
        CompletedSection.Split(items, t => t.Uid, t => t.Parent, t => t.Done, t => t.CompletedAt);

    private static string Names(IEnumerable<(T Item, int Depth)> rows) => string.Join(" ", rows.Select(r => new string('-', r.Depth) + r.Item.Uid));

    [Fact]
    public void DoneTreesMoveDownNewestFirst()
    {
        CompletedSplit<T> split = Split(
            new T("a", null, false),
            new T("old", null, true, "2026-11-01T10:00:00Z"),
            new T("new", null, true, "2026-12-01T10:00:00Z"),
            new T("b", null, false));

        Assert.Equal("a b", Names(split.Open));
        Assert.Equal("new old", Names(split.Completed));
        Assert.Equal(["old", "new"], split.Deletable.Select(t => t.Uid));
    }

    [Fact]
    public void ADoneSubtaskStaysUnderItsOpenParentButCanBeDeleted()
    {
        CompletedSplit<T> split = Split(new T("p", null, false), new T("c", "p", true), new T("d", "p", false));

        Assert.Equal("p -c -d", Names(split.Open));
        Assert.Empty(split.Completed);
        Assert.Equal(["c"], split.Deletable.Select(t => t.Uid));
    }

    [Fact]
    public void AnOpenSubtaskKeepsItsDoneParentInTheOpenSectionAndUndeleted()
    {
        CompletedSplit<T> split = Split(new T("p", null, true), new T("c", "p", false), new T("e", "p", true));

        Assert.Equal("p -c -e", Names(split.Open));
        Assert.Empty(split.Completed);
        Assert.Equal(["e"], split.Deletable.Select(t => t.Uid));
    }

    [Fact]
    public void AWhollyDoneTreeMovesTogetherAndIsDeletedFromItsTop()
    {
        CompletedSplit<T> split = Split(new T("p", null, true, "2026-12-01T10:00:00Z"), new T("c", "p", true), new T("g", "c", true));

        Assert.Empty(split.Open);
        Assert.Equal("p -c --g", Names(split.Completed));
        Assert.Equal(["p"], split.Deletable.Select(t => t.Uid));
    }
}
