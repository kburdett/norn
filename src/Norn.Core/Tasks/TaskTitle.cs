using System.Buffers;

namespace Norn.Core.Tasks;

/// <summary>A task's title as Norn shows it.</summary>
public static class TaskTitle
{
    /// <summary>The title, or "(no title)" if there isn't one, or it's blank.</summary>
    public static string Of(string? summary) => string.IsNullOrWhiteSpace(summary) ? "(no title)" : summary;

    /// <summary>
    /// The title as the lists show it: its Markdown as styles (bold, italic, code, strikethrough),
    /// and a link as its words, since a click there opens the task.
    /// </summary>
    public static IReadOnlyList<NoteInline> Runs(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        if (title.AsSpan().IndexOfAny(s_markdown) < 0) return [new NoteInline(title)]; // nearly all of them
        IReadOnlyList<NoteInline> runs = Notes.ParseTitle(title);
        return runs.Any(r => !string.IsNullOrWhiteSpace(r.Text)) ? runs : [new NoteInline(title)];
    }

    /// <summary>The title's words, without its Markdown: for a screen reader, or where there are no styles.</summary>
    public static string Plain(string title) => string.Concat(Runs(title).Select(r => r.Text));

    /// <summary>What Markdown in a line of text needs at least one of.</summary>
    private static readonly SearchValues<char> s_markdown = SearchValues.Create("*_`~[<\\&");
}
