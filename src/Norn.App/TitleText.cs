using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Norn.Core.Tasks;
using Windows.UI.Text;

namespace Norn.App;

/// <summary>A task's title in a TextBlock, with its Markdown shown as styles: <c>local:TitleText.Title="{x:Bind Title}"</c>.</summary>
public static class TitleText
{
    public static DependencyProperty TitleProperty { get; } =
        DependencyProperty.RegisterAttached("Title", typeof(string), typeof(TitleText), new PropertyMetadata("", OnTitleChanged));

    private static readonly FontFamily s_mono = new("Cascadia Mono, Consolas");

    public static string GetTitle(TextBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        return (string)block.GetValue(TitleProperty);
    }

    public static void SetTitle(TextBlock block, string value)
    {
        ArgumentNullException.ThrowIfNull(block);
        block.SetValue(TitleProperty, value);
    }

    private static void OnTitleChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBlock block) return;
        IReadOnlyList<NoteInline> runs = TaskTitle.Runs(e.NewValue as string ?? "");
        if (runs is [{ Style: NoteStyle.None } only])
        {
            block.Text = only.Text;
            return;
        }
        block.Inlines.Clear();
        foreach (NoteInline inline in runs) block.Inlines.Add(StyledRun(inline));
    }

    /// <summary>A run of text in its style, for a title or a note.</summary>
    internal static Run StyledRun(NoteInline inline)
    {
        Run run = new() { Text = inline.Text };
        if (inline.Style.HasFlag(NoteStyle.Bold)) run.FontWeight = FontWeights.SemiBold;
        if (inline.Style.HasFlag(NoteStyle.Italic)) run.FontStyle = FontStyle.Italic;
        if (inline.Style.HasFlag(NoteStyle.Strikethrough)) run.TextDecorations = TextDecorations.Strikethrough;
        if (inline.Style.HasFlag(NoteStyle.Code)) run.FontFamily = s_mono;
        return run;
    }
}
