using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Norn.App.ViewModels;
using Norn.Core.Tasks;
using Windows.Foundation;

namespace Norn.App;

/// <summary>The task list's right-click menu (also Shift+F10, the Menu key, or press and hold).</summary>
public sealed partial class MainWindow
{
    private void OnTaskContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (RowAt(args.OriginalSource) is not (TaskRowViewModel row, { } container)) return;
        args.Handled = true;
        TaskList.SelectedItem = row; // shows which task the menu is for
        FlyoutShowOptions where = new();
        if (args.TryGetPosition(container, out Point at)) where.Position = at; // none from the keyboard: beside the row
        TaskMenu(row).ShowAt(container, where);
    }

    /// <summary>
    /// The list row an element is in (or is), and its container; nulls if it isn't in one. The list
    /// says which element is a container: under Native AOT, testing for ListViewItem finds none.
    /// </summary>
    private (object? Item, FrameworkElement? Container) RowAt(object? source)
    {
        for (DependencyObject? at = source as DependencyObject; at is not null && !ReferenceEquals(at, TaskList); at = VisualTreeHelper.GetParent(at))
            if (TaskList.ItemFromContainer(at) is { } item) return (item, at as FrameworkElement ?? TaskList);
        return (null, null);
    }

    private MenuFlyout TaskMenu(TaskRowViewModel row)
    {
        MenuFlyout menu = new();
        menu.Items.Add(MenuItem("Open", "\uE8A7", "Enter", () =>
        {
            ViewModel.OpenDetail(row.ItemId);
            return Task.CompletedTask;
        }));
        menu.Items.Add(MenuItem(row.IsCompleted ? "Mark as not done" : "Complete", "\uE73E", "Space", () => ViewModel.ToggleCompletedAsync(row), row));
        if (row is { IsRecurring: true, IsCompleted: false })
            menu.Items.Add(MenuItem("Complete forever", "\uE8D8", "", () => ViewModel.CompleteForeverAsync(row), row));

        menu.Items.Add(new MenuFlyoutSeparator());
        DateOnly today = DateOnly.FromDateTime(ViewModel.Now.DateTime);
        DateOnly nextWeek = Reschedule.NextWeek(today);
        MenuFlyoutSubItem due = new() { Text = "Due", Icon = new FontIcon { Glyph = "\uE787" }, IsEnabled = row.CanToggle };
        due.Items.Add(MenuItem("Today", null, "", () => ViewModel.RescheduleAsync(row, today), row));
        due.Items.Add(MenuItem("Tomorrow", null, "", () => ViewModel.RescheduleAsync(row, today.AddDays(1)), row));
        due.Items.Add(MenuItem($"Next week ({nextWeek.ToString("ddd, MMM d", CultureInfo.CurrentCulture)})", null, "",
            () => ViewModel.RescheduleAsync(row, nextWeek), row));
        menu.Items.Add(due);

        MenuFlyoutSubItem priority = new() { Text = "Priority", Icon = new FontIcon { Glyph = "\uE7C1" }, IsEnabled = row.CanToggle };
        for (int level = Priority.None; level <= Priority.High; level++)
        {
            int chosen = level;
            RadioMenuFlyoutItem item = new() { Text = Priority.Describe(level), GroupName = "Priority", IsChecked = level == row.PriorityLevel };
            item.Click += async (_, _) => await FromMenuAsync(row, () => ViewModel.SetPriorityAsync(row, chosen));
            priority.Items.Add(item);
        }
        menu.Items.Add(priority);

        IReadOnlyList<TaskListViewModel> targets = ViewModel.MoveTargets(row);
        MenuFlyoutSubItem move = new() { Text = "Move to", Icon = new FontIcon { Glyph = "\uE8DE" }, IsEnabled = row.CanToggle && targets.Count > 0 };
        foreach (TaskListViewModel list in targets)
            move.Items.Add(MenuItem(list.Name, null, "", () => ViewModel.MoveTaskAsync(row.ItemId, row.Title, list.Id), row));
        menu.Items.Add(move);

        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("Delete…", "\uE74D", "Del", () => ConfirmAndDeleteAsync(row.ItemId, row.Title), row));
        return menu;
    }

    /// <param name="edited">The task it changes: disabled when that can't be edited. Null if it only shows something.</param>
    private MenuFlyoutItem MenuItem(string text, string? glyph, string keys, Func<Task> action, TaskRowViewModel? edited = null)
    {
        MenuFlyoutItem item = new() { Text = text, KeyboardAcceleratorTextOverride = keys, IsEnabled = edited is null or { CanToggle: true } };
        if (glyph is not null) item.Icon = new FontIcon { Glyph = glyph };
        item.Click += async (_, _) => await FromMenuAsync(edited, action);
        return item;
    }

    private async Task FromMenuAsync(TaskRowViewModel? edited, Func<Task> action)
    {
        if (edited is not null) _editedIndex = Math.Max(0, ViewModel.Tasks.IndexOf(edited));
        await action();
    }
}
