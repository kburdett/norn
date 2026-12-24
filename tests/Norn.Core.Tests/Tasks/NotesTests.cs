using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public class NotesTests
{
    private static NoteInline OnlyLink(string text) => Assert.Single(Notes.Linkify(text), i => i.Link is not null);

    [Theory]
    [InlineData("See https://example.com/a?b=1 for details", "https://example.com/a?b=1")]
    [InlineData("See www.example.com.", "https://www.example.com/")]
    [InlineData("(http://example.com/x)", "http://example.com/x")]
    public void WebAddresses(string text, string expected)
    {
        NoteInline link = OnlyLink(text);
        Assert.Equal(NoteLinkKind.Web, link.LinkKind);
        Assert.Equal(new Uri(expected), link.Link);
    }

    [Fact]
    public void EmailAddresses()
    {
        NoteInline link = OnlyLink("Write to ana.lumiere+tasks@example.org about it");
        Assert.Equal("ana.lumiere+tasks@example.org", link.Text);
        Assert.Equal(NoteLinkKind.Email, link.LinkKind);
        Assert.Equal("mailto", link.Link!.Scheme);
    }

    [Theory]
    [InlineData("Call 555-867-5309 today", "555-867-5309", "tel:5558675309")]
    [InlineData("Call (555) 867-5309", "(555) 867-5309", "tel:5558675309")]
    [InlineData("Office +44 20 7946 0958.", "+44 20 7946 0958", "tel:+442079460958")]
    public void PhoneNumbers(string text, string shown, string tel)
    {
        NoteInline link = OnlyLink(text);
        Assert.Equal(shown, link.Text);
        Assert.Equal(NoteLinkKind.Phone, link.LinkKind);
        Assert.Equal(tel, link.Link!.OriginalString);
    }

    [Theory]
    [InlineData("Meet at 1600 Pennsylvania Avenue NW, Washington, DC 20500 at noon", "1600 Pennsylvania Avenue NW, Washington, DC 20500")]
    [InlineData("Drop off at 42 Main St, Springfield", "42 Main St, Springfield")]
    [InlineData("Pick up from 221 Baker St. Apt 2B", "221 Baker St. Apt 2B")]
    public void StreetAddressesOpenInGoogleMaps(string text, string address)
    {
        NoteInline link = OnlyLink(text);
        Assert.Equal(address, link.Text);
        Assert.Equal(NoteLinkKind.Address, link.LinkKind);
        Assert.Equal(MapLinks.Search(address, MapProvider.Google), link.Link);
        Assert.StartsWith("https://www.google.com/maps/search/", link.Link!.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public void StreetAddressesOpenInTheChosenMap()
    {
        IReadOnlyList<NoteBlock> blocks = Notes.Parse("Drop off at 42 Main St, Springfield", MapProvider.OpenStreetMap);
        NoteInline link = Assert.Single(blocks[0].Inlines, i => i.Link is not null);
        Assert.Equal("https://www.openstreetmap.org/search?query=42%20Main%20St%2C%20Springfield", link.Link!.OriginalString);
    }

    [Theory]
    [InlineData("Due 2026-12-05, 3 more days")]
    [InlineData("Buy 12 eggs and 2 loaves")]
    [InlineData("Version 1.2.3 of the app")]
    [InlineData("Order #12345 shipped")]
    public void OrdinaryTextHasNoLinks(string text) => Assert.DoesNotContain(Notes.Linkify(text), i => i.Link is not null);

    [Fact]
    public void LinkifiedTextKeepsEverySegment()
    {
        string text = "Call 555-867-5309 or email a@b.com, thanks";
        Assert.Equal(text, string.Concat(Notes.Linkify(text).Select(i => i.Text)));
    }

    [Fact]
    public void MarkdownBlocksAndStyles()
    {
        IReadOnlyList<NoteBlock> blocks = Notes.Parse(
            "# Plan\nSome **bold** and *italic* and `code` and ~~gone~~.\n\n- one\n- [x] done\n1. first\n\n> quoted\n\n```\nraw *text*\n```");

        Assert.Equal(NoteBlockKind.Heading, blocks[0].Kind);
        Assert.Equal(1, blocks[0].Level);

        IReadOnlyList<NoteInline> styles = blocks[1].Inlines;
        Assert.Contains(styles, i => i.Text == "bold" && i.Style == NoteStyle.Bold);
        Assert.Contains(styles, i => i.Text == "italic" && i.Style == NoteStyle.Italic);
        Assert.Contains(styles, i => i.Text == "code" && i.Style == NoteStyle.Code);
        Assert.Contains(styles, i => i.Text == "gone" && i.Style == NoteStyle.Strikethrough);

        Assert.Equal(("•", "one"), (blocks[2].Marker, blocks[2].Inlines[0].Text));
        Assert.Equal("☑", blocks[3].Marker);
        Assert.Equal("1.", blocks[4].Marker);
        Assert.Equal(NoteBlockKind.Quote, blocks[5].Kind);
        Assert.Equal(NoteBlockKind.Code, blocks[6].Kind);
        Assert.Equal("raw *text*", blocks[6].Inlines[0].Text);
    }

    [Fact]
    public void SingleLineBreaksAreKeptAsWrittenOnAPhone()
    {
        NoteBlock block = Assert.Single(Notes.Parse("Milk\nEggs\nBread"));
        Assert.Equal(["Milk", "\n", "Eggs", "\n", "Bread"], block.Inlines.Select(i => i.Text));
    }

    [Fact]
    public void MarkdownLinksAndLinksInPlainText()
    {
        IReadOnlyList<NoteInline> inlines = Notes.Parse("[the form](https://example.gov/form) or call 555-867-5309")[0].Inlines;
        Assert.Contains(inlines, i => i.Text == "the form" && i.Link == new Uri("https://example.gov/form"));
        Assert.Contains(inlines, i => i.LinkKind == NoteLinkKind.Phone);
    }

    [Theory]
    [InlineData("[click](javascript:alert(1))")]
    [InlineData("[open](file:///C:/Windows/System32/calc.exe)")]
    [InlineData("[app](ms-settings:privacy)")]
    public void UnsafeLinksAreNotClickable(string markdown)
    {
        IReadOnlyList<NoteInline> inlines = Notes.Parse(markdown)[0].Inlines;
        Assert.All(inlines, i => Assert.Null(i.Link));
    }

    [Fact]
    public void HtmlIsShownAsText()
    {
        string text = string.Concat(Notes.Parse("<b>not bold</b> <script>x</script>").SelectMany(b => b.Inlines).Select(i => i.Text));
        Assert.Contains("<b>", text, StringComparison.Ordinal);
        Assert.Contains("<script>", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ABlockOfHtmlIsShownAsTypedNeverInterpreted()
    {
        const string Html = "<div onclick=\"steal()\">\n<img src=x onerror=alert(1)>\n</div>";
        NoteBlock block = Assert.Single(Notes.Parse(Html));
        Assert.Equal(NoteBlockKind.Paragraph, block.Kind);
        Assert.Equal(Html, Text(block));
        Assert.All(block.Inlines, i => Assert.Null(i.Link));
    }

    [Fact]
    public void HtmlInsideASentenceIsShownAsTyped()
    {
        NoteBlock block = Assert.Single(Notes.Parse("Click <a href=\"javascript:alert(1)\">here</a> now"));
        Assert.Equal("Click <a href=\"javascript:alert(1)\">here</a> now", Text(block));
        Assert.All(block.Inlines, i => Assert.Null(i.Link));
    }

    [Fact]
    public void AListItemsOwnBlocksAreIndentedUnderIt()
    {
        IReadOnlyList<NoteBlock> blocks = Notes.Parse("- Pack\n  - Socks\n  - Shirts\n\n  More about packing\n- Leave");
        Assert.Equal(
            [("Pack", 1, "•"), ("Socks", 2, "•"), ("Shirts", 2, "•"), ("More about packing", 1, null), ("Leave", 1, "•")],
            blocks.Select(b => (Text(b), b.Level, b.Marker)));
    }

    [Fact]
    public void CheckboxesShowWhetherTheyreTicked()
    {
        IReadOnlyList<NoteBlock> blocks = Notes.Parse("- [ ] to do\n- [x] done");
        Assert.Equal(["☐", "☑"], blocks.Select(b => b.Marker));
        Assert.Equal(["to do", "done"], blocks.Select(b => Text(b).Trim()));
    }

    [Theory]
    [InlineData("See <https://example.com/a> soon", "https://example.com/a", "https://example.com/a", NoteLinkKind.Web)]
    [InlineData("Ask <ana@example.org> soon", "ana@example.org", "mailto:ana@example.org", NoteLinkKind.Email)]
    public void AddressesInAngleBracketsAreLinks(string markdown, string shown, string target, NoteLinkKind kind)
    {
        NoteInline link = Assert.Single(Notes.Parse(markdown)[0].Inlines, i => i.Link is not null);
        Assert.Equal((shown, new Uri(target), kind), (link.Text, link.Link, link.LinkKind));
    }

    [Fact]
    public void AnUnsafeAddressInAngleBracketsIsOnlyText()
    {
        NoteBlock block = Assert.Single(Notes.Parse("Open <file:///C:/Windows/System32/calc.exe> now"));
        Assert.Contains("calc.exe", Text(block), StringComparison.Ordinal);
        Assert.All(block.Inlines, i => Assert.Equal((null, NoteLinkKind.None), (i.Link, i.LinkKind)));
    }

    [Fact]
    public void APictureIsOnlyItsDescription()
    {
        NoteBlock block = Assert.Single(Notes.Parse("Map: ![the *route*](https://tracker.example.com/pixel.png)"));
        Assert.Equal("Map: [the route]", Text(block));
        Assert.All(block.Inlines, i => Assert.Null(i.Link)); // nothing to fetch or open
    }

    [Fact]
    public void ALinkWithNoTextShowsItsAddress()
    {
        NoteInline link = Assert.Single(Notes.Parse("[](https://example.com/x)")[0].Inlines);
        Assert.Equal(("https://example.com/x", new Uri("https://example.com/x")), (link.Text, link.Link));
    }

    [Fact]
    public void EntitiesAreShownAsTheCharacterTheyMean() =>
        Assert.Equal("Fish & chips © 2026", Text(Assert.Single(Notes.Parse("Fish &amp; chips &copy; 2026"))));

    [Fact]
    public void ARuleIsShownAsALine()
    {
        IReadOnlyList<NoteBlock> blocks = Notes.Parse("Before\n\n***\n\nAfter");
        Assert.Equal(["Before", "———", "After"], blocks.Select(Text));
    }

    private static string Text(NoteBlock block) => string.Concat(block.Inlines.Select(i => i.Text));

    [Fact]
    public void NoNotesNoBlocks() => Assert.Empty(Notes.Parse("  "));

    [Theory]
    [InlineData("Plain text", "Plain", "Plain|")]
    [InlineData("Some **bold** words", "Some bold", "Some **bold|")]
    [InlineData("- milk\n- eggs", "• milk\n• eg", "- milk\n- eg|")]
    [InlineData("See [the guide](https://example.com) first", "See the gui", "See [the gui|")]
    [InlineData("One\n\nTwo", "One\nTwo", "One\n\nTwo|")]
    [InlineData("Anything", "", "|")]
    public void AClickInFormattedNotesIsFoundInWhatWasTyped(string source, string shown, string expected) =>
        Assert.Equal(expected, source[..Notes.SourceIndex(source, shown)] + "|");
}
