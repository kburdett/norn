using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Norn.Core.Tasks;

namespace Norn.App;

/// <summary>Says what some tasks are sorted by, and opens the choices (design: "Sorting").</summary>
public sealed partial class SortButton : DropDownButton
{
    private static int s_made;

    private readonly TextBlock _text = new();
    private readonly List<RadioMenuFlyoutItem> _choices = [];

    public SortButton()
    {
        // At least 120 wide, so 32 high is enough for a finger (design: "UI and UX").
        (MinWidth, MinHeight) = (120, 32);
        MenuFlyout menu = new() { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        string group = $"Sort{s_made++}"; // a group is shared by every menu that names it
        foreach (TaskSort sort in Enum.GetValues<TaskSort>())
        {
            RadioMenuFlyoutItem choice = new() { Text = TaskSorts.Name(sort), GroupName = group };
            choice.Click += (_, _) => SortChosen?.Invoke(this, sort);
            _choices.Add(choice);
            menu.Items.Add(choice);
        }
        Flyout = menu;
        StackPanel content = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(new FontIcon { Glyph = "\uE8CB", FontSize = 14 }); // Sort
        content.Children.Add(_text);
        Content = content;
        Show();
    }

    /// <summary>Another was chosen; the button shows it once <see cref="Sort"/> is set.</summary>
    public event EventHandler<TaskSort>? SortChosen;

    public TaskSort Sort
    {
        get;
        set
        {
            field = value;
            Show();
        }
    }

    private void Show()
    {
        _text.Text = TaskSorts.Name(Sort);
        for (int i = 0; i < _choices.Count; i++) _choices[i].IsChecked = i == (int)Sort;
        AutomationProperties.SetName(this, $"Sort by: {_text.Text}");
        ToolTipService.SetToolTip(this, $"Sorted by {_text.Text.ToLowerInvariant()}");
    }
}
