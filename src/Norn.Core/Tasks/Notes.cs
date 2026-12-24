using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.TaskLists;
using Markdig.Parsers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Norn.Core.Tasks;

public enum NoteBlockKind
{
    Paragraph,
    Heading,
    ListItem,
    Quote,
    Code,
}

[Flags]
public enum NoteStyle
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Code = 4,
    Strikethrough = 8,
}

public enum NoteLinkKind
{
    None,
    Web,
    Email,
    Phone,
    Address,
}

/// <summary>A run of text in a note: its style, and where it links to (if anywhere). "\n" is a line break.</summary>
public sealed record NoteInline(string Text, NoteStyle Style = NoteStyle.None, Uri? Link = null, NoteLinkKind LinkKind = NoteLinkKind.None)
{
    public bool IsLineBreak => Text == "\n";
}

/// <summary>
/// One block of a note, flattened for display: a paragraph, a heading (<paramref name="Level"/> 1–6),
/// a list item (<paramref name="Level"/> is its nesting depth, <paramref name="Marker"/> "•", "1." or
/// a checkbox), a quoted paragraph, or code.
/// </summary>
public sealed record NoteBlock(NoteBlockKind Kind, IReadOnlyList<NoteInline> Inlines, int Level = 0, string? Marker = null);

/// <summary>
/// Task notes (DESCRIPTION) for display: Markdown, plus links found in plain text: web
/// addresses, email addresses, phone numbers and street addresses (design: "Detail pane").
/// The text itself is never changed; this is only how it's shown.
/// </summary>
/// <remarks>
/// Notes come from the server and from other apps, so they're untrusted: only http, https,
/// mailto and tel links are made clickable, never <c>file:</c>, <c>javascript:</c> or a custom
/// protocol, and raw HTML is shown as text.
/// </remarks>
public static partial class Notes
{
    // Single line breaks are kept: notes written on a phone rely on them, unlike Markdown's rule.
    private static readonly MarkdownPipeline s_pipeline = new MarkdownPipelineBuilder()
        .UseAutoLinks()
        .UseTaskLists()
        .UseEmphasisExtras()
        .UseSoftlineBreakAsHardlineBreak()
        .Build();

    // A title is one line of text, so nothing at its start makes it a list, a heading or a quote
    // ("1. Call Bob"), and of the extras only ~~strikethrough~~ is common enough to be meant.
    private static readonly MarkdownPipeline s_titlePipeline = TitlePipeline();

    private static MarkdownPipeline TitlePipeline()
    {
        MarkdownPipelineBuilder builder = new MarkdownPipelineBuilder().UseEmphasisExtras(EmphasisExtraOptions.Strikethrough);
        builder.BlockParsers.Clear();
        builder.BlockParsers.Add(new ParagraphBlockParser());
        return builder.Build();
    }

    /// <summary>A title's styled text, with a link as just its words: see <see cref="TaskTitle.Runs"/>.</summary>
    internal static IReadOnlyList<NoteInline> ParseTitle(string title)
    {
        List<NoteInline> runs = [];
        foreach (ParagraphBlock block in Markdown.Parse(title, s_titlePipeline).OfType<ParagraphBlock>())
            AddInlines(runs, block.Inline!, NoteStyle.None, MapProvider.Google);
        return runs.Select(r => r with { Link = null, LinkKind = NoteLinkKind.None }).ToList();
    }

    /// <param name="maps">Where street addresses open.</param>
    public static IReadOnlyList<NoteBlock> Parse(string? text, MapProvider maps = MapProvider.Google)
    {
        List<NoteBlock> blocks = new();
        if (string.IsNullOrWhiteSpace(text)) return blocks;
        MarkdownDocument document = Markdown.Parse(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'), s_pipeline);
        foreach (Block block in document) AddBlock(blocks, block, listDepth: 0, quoted: false, maps);
        return blocks;
    }

    /// <summary>
    /// Where in <paramref name="source"/>, notes as typed, the formatted text <paramref name="shown"/>
    /// ends: where the cursor goes when the formatted notes are clicked there. The two differ by
    /// the Markdown itself, so what's shown is followed through the source, skipping what isn't shown.
    /// </summary>
    public static int SourceIndex(string source, string shown)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(shown);
        int at = 0;
        foreach (char c in shown)
        {
            if (char.IsWhiteSpace(c)) continue; // line breaks and spacing differ
            int found = source.IndexOf(c, at);
            if (found >= 0) at = found + 1; // otherwise Norn's own, such as a list's bullet
        }
        return at;
    }

    private static void AddBlock(List<NoteBlock> blocks, Block block, int listDepth, bool quoted, MapProvider maps)
    {
        switch (block)
        {
            case HeadingBlock heading:
                blocks.Add(new NoteBlock(NoteBlockKind.Heading, Inlines(heading.Inline, maps), heading.Level));
                break;
            case ParagraphBlock paragraph:
                blocks.Add(new NoteBlock(quoted ? NoteBlockKind.Quote : NoteBlockKind.Paragraph, Inlines(paragraph.Inline, maps), listDepth));
                break;
            case FencedCodeBlock or CodeBlock:
                string code = string.Join('\n', ((LeafBlock)block).Lines.Lines.Take(((LeafBlock)block).Lines.Count).Select(l => l.ToString()));
                blocks.Add(new NoteBlock(NoteBlockKind.Code, [new NoteInline(code, NoteStyle.Code)], listDepth));
                break;
            case HtmlBlock html:
                // Shown as typed, never interpreted.
                string raw = string.Join('\n', html.Lines.Lines.Take(html.Lines.Count).Select(l => l.ToString()));
                blocks.Add(new NoteBlock(NoteBlockKind.Paragraph, Linkify(raw, NoteStyle.None, maps), listDepth));
                break;
            case QuoteBlock quote:
                foreach (Block child in quote) AddBlock(blocks, child, listDepth, quoted: true, maps);
                break;
            case ListBlock list:
                int number = int.TryParse(list.OrderedStart, System.Globalization.CultureInfo.InvariantCulture, out int start) ? start : 1;
                foreach (ListItemBlock item in list.OfType<ListItemBlock>())
                {
                    string marker = list.IsOrdered ? $"{number++}." : "•";
                    bool first = true;
                    foreach (Block child in item)
                    {
                        if (first && child is ParagraphBlock paragraph)
                        {
                            ContainerInline? inlines = paragraph.Inline;
                            if (inlines?.FirstChild is TaskList task) marker = task.Checked ? "☑" : "☐";
                            blocks.Add(new NoteBlock(NoteBlockKind.ListItem, Inlines(inlines, maps), listDepth + 1, marker));
                        }
                        else
                        {
                            AddBlock(blocks, child, listDepth + 1, quoted, maps);
                        }
                        first = false;
                    }
                }
                break;
            case ThematicBreakBlock:
                blocks.Add(new NoteBlock(NoteBlockKind.Paragraph, [new NoteInline("———")], listDepth));
                break;
            case ContainerBlock container:
                foreach (Block child in container) AddBlock(blocks, child, listDepth, quoted, maps);
                break;
        }
    }

    private static List<NoteInline> Inlines(ContainerInline? container, MapProvider maps)
    {
        List<NoteInline> inlines = new();
        if (container is not null) AddInlines(inlines, container, NoteStyle.None, maps);

        // Trim the line break a list item's checkbox or a trailing soft break can leave behind.
        while (inlines.Count > 0 && inlines[^1].IsLineBreak) inlines.RemoveAt(inlines.Count - 1);
        return inlines;
    }

    private static void AddInlines(List<NoteInline> inlines, ContainerInline container, NoteStyle style, MapProvider maps)
    {
        foreach (Inline inline in container)
        {
            switch (inline)
            {
                case TaskList:
                    break; // shown as the list item's marker
                case LiteralInline literal:
                    inlines.AddRange(Linkify(literal.Content.ToString(), style, maps));
                    break;
                case CodeInline code:
                    inlines.Add(new NoteInline(code.Content, style | NoteStyle.Code));
                    break;
                case LineBreakInline:
                    inlines.Add(new NoteInline("\n"));
                    break;
                case AutolinkInline auto:
                    Uri? autoLink = SafeLink(auto.IsEmail ? "mailto:" + auto.Url : auto.Url);
                    inlines.Add(new NoteInline(auto.Url, style, autoLink,
                        autoLink is null ? NoteLinkKind.None : auto.IsEmail ? NoteLinkKind.Email : NoteLinkKind.Web));
                    break;
                case LinkInline { IsImage: true } image:
                    inlines.Add(new NoteInline($"[{TextOf(image)}]", style)); // no images: notes stay text
                    break;
                case LinkInline link:
                    Uri? target = SafeLink(link.Url);
                    NoteLinkKind kind = target is null ? NoteLinkKind.None : KindOf(target);
                    int before = inlines.Count;
                    AddInlines(inlines, link, style, maps);
                    if (inlines.Count == before) inlines.Add(new NoteInline(link.Url ?? "", style));
                    for (int i = before; i < inlines.Count; i++)
                        if (!inlines[i].IsLineBreak) inlines[i] = inlines[i] with { Link = target, LinkKind = kind };
                    break;
                case EmphasisInline emphasis:
                    NoteStyle added = emphasis.DelimiterChar == '~' ? NoteStyle.Strikethrough
                        : emphasis.DelimiterCount >= 2 ? NoteStyle.Bold : NoteStyle.Italic;
                    AddInlines(inlines, emphasis, style | added, maps);
                    break;
                case HtmlEntityInline entity:
                    inlines.Add(new NoteInline(entity.Transcoded.ToString(), style));
                    break;
                case HtmlInline html:
                    inlines.Add(new NoteInline(html.Tag, style));
                    break;
                case ContainerInline other:
                    AddInlines(inlines, other, style, maps);
                    break;
                default:
                    inlines.Add(new NoteInline(inline.ToString() ?? "", style));
                    break;
            }
        }
    }

    private static string TextOf(ContainerInline container)
    {
        StringBuilder text = new();
        foreach (LiteralInline literal in container.Descendants<LiteralInline>()) text.Append(literal.Content.ToString());
        return text.ToString();
    }

    /// <summary>The link if it's one Norn will open: http, https, mailto or tel. "www." means https.</summary>
    internal static Uri? SafeLink(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        if (url.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return null;
        return uri.Scheme is "http" or "https" or "mailto" or "tel" ? uri : null;
    }

    private static NoteLinkKind KindOf(Uri uri) => uri.Scheme switch
    {
        "mailto" => NoteLinkKind.Email,
        "tel" => NoteLinkKind.Phone,
        _ => NoteLinkKind.Web,
    };

    // ---- Links in plain text ----

    /// <summary>Splits plain text into runs, with web, email, phone and street addresses as links.</summary>
    public static IReadOnlyList<NoteInline> Linkify(string text, NoteStyle style = NoteStyle.None, MapProvider maps = MapProvider.Google)
    {
        ArgumentNullException.ThrowIfNull(text);
        List<NoteInline> result = new();
        int at = 0;
        try
        {
            foreach (Match match in LinkPattern().Matches(text))
            {
                (string value, Uri? uri, NoteLinkKind kind) = Classify(match, maps);
                if (uri is null) continue;
                if (match.Index > at) result.Add(new NoteInline(text[at..match.Index], style));
                result.Add(new NoteInline(value, style, uri, kind));
                at = match.Index + value.Length;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Text so odd that finding links ran out of time: show it all as plain text instead.
            return text.Length == 0 ? [] : [new NoteInline(text, style)];
        }
        if (at < text.Length) result.Add(new NoteInline(text[at..], style));
        return result;
    }

    private static (string Value, Uri? Uri, NoteLinkKind Kind) Classify(Match match, MapProvider maps)
    {
        if (match.Groups["url"].Success)
        {
            // Trailing punctuation belongs to the sentence, not the link ("see example.com.").
            string url = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', '\'', '"');
            return (url, SafeLink(url), NoteLinkKind.Web);
        }
        if (match.Groups["email"].Success)
            return (match.Value, SafeLink("mailto:" + match.Value), NoteLinkKind.Email);
        if (match.Groups["phone"].Success)
        {
            string digits = new(match.Value.Where(char.IsDigit).ToArray());
            string plus = match.Value.TrimStart().StartsWith('+') ? "+" : "";
            return digits.Length is >= 7 and <= 15
                ? (match.Value, new Uri("tel:" + plus + digits), NoteLinkKind.Phone)
                : (match.Value, null, NoteLinkKind.None);
        }
        string address = match.Value.TrimEnd('.', ',');
        return (address, MapLinks.Search(address, maps), NoteLinkKind.Address);
    }

    /// <summary>
    /// Web addresses; email addresses; phone numbers (North American 3-3-4, or international with
    /// a leading +); and US-style street addresses: a house number, capitalized street words, a
    /// street type, then optionally a direction, unit, city, state and ZIP code.
    /// </summary>
    [GeneratedRegex("""
        (?<url>\b(?:https?://|www\.)[^\s<>"]+)
        | (?<email>\b[\w.+-]+@[\w-]+(?:\.[\w-]+)+\b)
        | (?<phone>(?<![\w+])(?:\+\d{1,3}[\s.-]?)?(?:\(\d{3}\)|\d{3})[\s.-]?\d{3}[\s.-]?\d{4}(?!\w)
            | (?<![\w+])\+\d[\d\s().-]{6,}\d(?!\w))
        | (?<address>\b\d{1,6}\s+(?:[A-Z0-9][\w.'-]*\s+){1,5}
            (?:Street|St|Avenue|Ave|Road|Rd|Boulevard|Blvd|Lane|Ln|Drive|Dr|Court|Ct|Way|Place|Pl
                |Parkway|Pkwy|Circle|Cir|Highway|Hwy|Terrace|Ter|Square|Sq|Trail|Trl)\b\.?
            (?:\s+(?:N|S|E|W|NE|NW|SE|SW)\b)?
            (?:,?\s+(?:Apt|Suite|Ste|Unit|\#)\.?\s*[\w-]+)?
            (?:,\s*[A-Z][\w.'-]*(?:\s+[A-Z][\w.'-]*){0,3})?
            (?:,\s*[A-Z]{2}(?:\s+\d{5}(?:-\d{4})?)?)?)
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex LinkPattern();

    /// <summary>Caps a match on pasted or synced text, so a pathological input fails fast instead of hanging.</summary>
    private const int RegexTimeoutMs = 1000;
}
