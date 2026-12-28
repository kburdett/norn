using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;


namespace Norn.App;

/// <summary>
/// The lines down a row's margin that tie subtasks to their parent (design: "Subtasks in lists"): one
/// under the checkbox of each task it's part of, which ends at the bottom of the checkbox of that task's
/// last subtask, and one from its own down to its subtasks. It goes where the row's checkbox does, and
/// reaches back into the indent.
/// </summary>
public sealed partial class SubtaskLines : Grid
{
    /// <summary>The middle of a checkbox, from where its row starts.</summary>
    private const double CheckBoxCenter = 16;

    /// <summary>From the middle of a checkbox, which is in the middle of its row, to its bottom edge.</summary>
    private const double CheckBoxHalf = 10;

    /// <summary>Rows have a little space between them, which the lines cross.</summary>
    private const double Gap = 4;

    public SubtaskLines() => IsHitTestVisible = false;

    /// <summary>How many levels down the row is.</summary>
    public int Depth
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Draw();
        }
    }

    /// <summary>Which of the lines go on past the row (<see cref="Norn.Core.Tasks.TreeRow{T}.LinesBelow"/>).</summary>
    public ulong LinesBelow
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Draw();
        }
    }

    /// <summary>Its subtasks are shown under it.</summary>
    public bool HasSubtasksBelow
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Draw();
        }
    }

    private void Draw()
    {
        Children.Clear();
        RowDefinitions.Clear();
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition());
        for (int level = 0; level < Depth; level++)
        {
            if (level < 64 && (LinesBelow & (1UL << level)) != 0) Add(level, new Thickness(0, -Gap, 0, -Gap), row: 0, rows: 2);
            else if (level == Depth - 1) Add(level, new Thickness(0, -Gap, 0, -CheckBoxHalf), row: 0, rows: 1); // its last subtask
        }
        // From just below the box, which is in the middle of the row.
        if (HasSubtasksBelow) Add(Depth, new Thickness(0, 14, 0, -Gap), row: 1, rows: 1);
    }

    private void Add(int level, Thickness margin, int row, int rows)
    {
        margin.Left = Bind.Indent(level - Depth).Left + CheckBoxCenter - 0.5;
        Border line = new()
        {
            Width = 1,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = margin,
            Style = (Style)Application.Current.Resources["SubtaskLineStyle"],
        };
        SetRow(line, row);
        SetRowSpan(line, rows);
        Children.Add(line);
    }
}
