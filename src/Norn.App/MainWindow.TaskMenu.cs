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

/// <summary>
/// A task's menu: a right-click in the list or on a subtask in the detail pane (also Shift+F10, the
/// Menu key, or press and hold), or the pane's "⋯".
/// </summary>
public sealed partial class MainWindow
{
    private void OnTaskContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (RowAt(args.OriginalSource) is not (TaskRowViewModel row, { } container)) return;
        args.Handled = true;
        TaskList.SelectedItem = row; // shows which task the menu is for
        FlyoutShowOptions where = new();
        if (args.TryGetPosition(container, out Point at)) where.Position = at; // none from the keyboard: beside the row
        TaskMenu(row, MenuPlace.List).ShowAt(container, where);
    }

    private void OnDetailMenuRequested(object? sender, EventArgs e)
    {
        if (ViewModel.PaneRow() is { } row) DetailPane.ShowMenu(TaskMenu(row, MenuPlace.Pane));
    }

    private void OnSubtaskMenuRequested(object? sender, SubtaskMenuRequest e) => TaskMenu(e.Row, MenuPlace.Subtask).ShowAt(e.Element, e.Where);

    /// <summary>Where a task's menu was opened, which decides what's in it and where the focus goes afterwards.</summary>
    private enum MenuPlace
    {
        /// <summary>A row in the task list.</summary>
        List,

        /// <summary>The detail pane's own task: without Open.</summary>
        Pane,

        /// <summary>A subtask in the detail pane: without Move to, since it stays in its parent's list.</summary>
        Subtask,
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

    private MenuFlyout TaskMenu(TaskRowViewModel row, MenuPlace place)
    {
        bool inPane = place != MenuPlace.List; // the keys shown only work in the list, which doesn't get the focus either
        MenuFlyout menu = new();
        if (place != MenuPlace.Pane)
        {
            menu.Items.Add(MenuItem("Open", "\uE8A7", inPane ? "" : "Enter", () =>
            {
                if (inPane) DetailPane.OpenSubtask(row);
                else ViewModel.OpenDetail(row.ItemId);
                return Task.CompletedTask;
            }));
        }
        menu.Items.Add(Edit(row.IsCompleted ? "Mark as not done" : "Complete", "\uE73E", "Space",
            () => ViewModel.ToggleCompletedAsync(row, fromList: !inPane)));
        if (row is { IsRecurring: true, IsCompleted: false })
            menu.Items.Add(Edit("Complete forever", "\uE8D8", "", () => ViewModel.CompleteForeverAsync(row, fromList: !inPane)));

        bool inFocus = ViewModel.IsInFocus(row);
        menu.Items.Add(Edit(inFocus ? "Remove from Focus" : "Add to Focus", inFocus ? "\uE8D9" : "\uE734", "",
            () => ViewModel.SetFocusAsync(row, !inFocus, fromList: !inPane)));

        menu.Items.Add(new MenuFlyoutSeparator());
        DateOnly today = DateOnly.FromDateTime(ViewModel.Now.DateTime);
        DateOnly nextWeek = Reschedule.NextWeek(today);
        MenuFlyoutSubItem due = new() { Text = "Due", Icon = new FontIcon { Glyph = "\uE787" }, IsEnabled = row.CanToggle };
        due.Items.Add(Edit("Today", null, "", () => ViewModel.RescheduleAsync(row, today, fromList: !inPane)));
        due.Items.Add(Edit("Tomorrow", null, "", () => ViewModel.RescheduleAsync(row, today.AddDays(1), fromList: !inPane)));
        due.Items.Add(Edit($"Next week ({nextWeek.ToString("ddd, MMM d", CultureInfo.CurrentCulture)})", null, "",
            () => ViewModel.RescheduleAsync(row, nextWeek, fromList: !inPane)));
        menu.Items.Add(due);

        MenuFlyoutSubItem priority = new() { Text = "Priority", Icon = new FontIcon { Glyph = "\uE7C1" }, IsEnabled = row.CanToggle };
        for (int level = Priority.None; level <= Priority.High; level++)
        {
            int chosen = level;
            RadioMenuFlyoutItem item = new() { Text = Priority.Describe(level), GroupName = "Priority", IsChecked = level == row.PriorityLevel };
            item.Click += async (_, _) => await EditAsync(() => ViewModel.SetPriorityAsync(row, chosen, fromList: !inPane));
            priority.Items.Add(item);
        }
        menu.Items.Add(priority);

        if (place != MenuPlace.Subtask)
        {
            IReadOnlyList<TaskListViewModel> targets = ViewModel.MoveTargets(row);
            MenuFlyoutSubItem move = new() { Text = "Move to", Icon = new FontIcon { Glyph = "\uE8DE" }, IsEnabled = row.CanToggle && targets.Count > 0 };
            foreach (TaskListViewModel list in targets)
                move.Items.Add(Edit(list.Name, null, "", () => ViewModel.MoveTaskAsync(row.ItemId, row.Title, list.Id, fromList: !inPane)));
            menu.Items.Add(move);
        }

        IReadOnlyList<MainViewModel.ParentChoice> parents = row.CanToggle ? ViewModel.ParentChoices(row) : [];
        MenuFlyoutItem under = Edit("Make a subtask of…", "\uE8A4", "", async () =>
        {
            if (await ParentPicker.AskAsync(Content.XamlRoot, row.Title, parents) is { } parent)
                await ViewModel.SetParentAsync(row, parent, fromList: !inPane);
        });
        under.IsEnabled = parents.Count > 0;
        menu.Items.Add(under);
        if (ViewModel.ParentTitleOf(row) is { } above)
            menu.Items.Add(Edit($"Take out of “{Shortened(above)}”", "\uE7A7", "", () => ViewModel.SetParentAsync(row, null, fromList: !inPane)));

        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Edit("Delete…", "\uE74D", "Del", () => ConfirmAndDeleteAsync(row.ItemId, row.Title, fromList: place != MenuPlace.Subtask)));
        return menu;

        // An item that changes the task: disabled when it can't be edited.
        MenuFlyoutItem Edit(string text, string? glyph, string keys, Func<Task> action)
        {
            MenuFlyoutItem item = MenuItem(text, glyph, inPane ? "" : keys, () => EditAsync(action));
            item.IsEnabled = row.CanToggle;
            return item;
        }

        async Task EditAsync(Func<Task> action)
        {
            if (!inPane) _editedIndex = Math.Max(0, ViewModel.Tasks.IndexOf(row));
            await action();
            // The edit rebuilt the pane, or the subtask's row.
            if (place == MenuPlace.Subtask) DetailPane.FocusSubtask(row.ItemId);
            else if (inPane && ViewModel.Detail?.ItemId == row.ItemId) DetailPane.FocusMenuButton();
        }
    }

    /// <summary>A title that would make a menu too wide is cut short.</summary>
    private static string Shortened(string title) => title.Length <= 30 ? title : title[..29].TrimEnd() + "…";

    private static MenuFlyoutItem MenuItem(string text, string? glyph, string keys, Func<Task> action)
    {
        MenuFlyoutItem item = new() { Text = text, KeyboardAcceleratorTextOverride = keys };
        if (glyph is not null) item.Icon = new FontIcon { Glyph = glyph };
        item.Click += async (_, _) => await action();
        return item;
    }
}
