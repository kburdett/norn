using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public sealed class TaskTitleTests
{
    [Theory]
    [InlineData("Buy milk", "Buy milk")]
    [InlineData(null, "(no title)")]
    [InlineData("", "(no title)")]
    [InlineData("  ", "(no title)")]
    public void ATaskWithoutATitleSaysSo(string? summary, string shown) => Assert.Equal(shown, TaskTitle.Of(summary));

    [Theory]
    [InlineData("Fix the `Add` button", "Fix the |Add:Code| button")]
    [InlineData("**Call** _Bob_ ~~today~~", "Call:Bold| |Bob:Italic| |today:Strikethrough")]
    [InlineData("Read [the guide](https://example.com)", "Read |the guide")] // a click opens the task, not the link
    [InlineData("Water plants", "Water plants")]
    public void MarkdownInATitleIsShownAsStyles(string title, string expected)
    {
        IReadOnlyList<NoteInline> runs = TaskTitle.Runs(title);
        Assert.Equal(expected, string.Join('|', runs.Select(r => r.Style == NoteStyle.None ? r.Text : $"{r.Text}:{r.Style}")));
        Assert.All(runs, r => Assert.Null(r.Link));
    }

    [Theory]
    [InlineData("1. Call Bob")]
    [InlineData("- 5 kg")]
    [InlineData("# of guests")]
    [InlineData("> 3 bids & a <b>decision</b>")]
    [InlineData("2 * 3 * 4 = snake_case_name")]
    [InlineData("C++ ++ ==x== ~1 hour")]
    [InlineData("[ref]: https://example.com")]
    [InlineData("**")]
    [InlineData("---")]
    [InlineData("[ ] buy milk")]
    public void ATitleThatOnlyLooksLikeMarkdownStaysAsTyped(string title) => Assert.Equal(title, TaskTitle.Plain(title));
}
