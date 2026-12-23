using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>A task list in the sidebar.</summary>
public sealed partial class TaskListViewModel(TaskListSummary list)
{
    public long Id { get; } = list.Id;

    public string Name { get; } = list.Name;

    public long AccountId { get; } = list.AccountId;

    public string AccountName { get; } = list.AccountName;

    public int OpenTasks { get; } = list.OpenTasks;

    public bool IsReadOnly { get; } = list.IsReadOnly;

    /// <summary>The list's own color from the server, or the accent color if it has none.</summary>
    public Brush ColorBrush { get; } = ListColor.Parse(list.Color) is { } c
        ? new SolidColorBrush(ColorHelper.FromArgb(c.A, c.R, c.G, c.B))
        : (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];

    /// <summary>The list's name: what screen readers announce for it in a picker.</summary>
    public override string ToString() => Name;
}
