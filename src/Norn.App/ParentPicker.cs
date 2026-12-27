using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Norn.App.ViewModels;

namespace Norn.App;

/// <summary>Asks which task another should go under: type to find it, and Enter takes the first.</summary>
internal static class ParentPicker
{
    /// <returns>Null if the user cancelled.</returns>
    public static async Task<MainViewModel.ParentChoice?> AskAsync(XamlRoot root, string title, IReadOnlyList<MainViewModel.ParentChoice> choices)
    {
        IReadOnlyList<MainViewModel.ParentChoice> found = [];
        TextBox search = new() { PlaceholderText = "Find a task in this list" };
        AutomationProperties.SetName(search, "Find a task");
        ListView list = new() { Height = 280, SelectionMode = ListViewSelectionMode.Single, SingleSelectionFollowsFocus = true };
        AutomationProperties.SetName(list, "Tasks in this list");
        TextBlock none = ConfirmDialog.Text("No open tasks match.");
        StackPanel content = new() { Spacing = 12, MinWidth = 400 };
        content.Children.Add(ConfirmDialog.Text($"“{title}” becomes a subtask of the task you choose, and keeps its own subtasks."));
        content.Children.Add(search);
        content.Children.Add(none);
        content.Children.Add(list);

        ContentDialog dialog = ConfirmDialog.Create(root, "Make this a subtask", content, "Make subtask");
        dialog.DefaultButton = ContentDialogButton.Primary; // it can be undone
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedIndex >= 0;
        search.TextChanged += (_, _) => Show();
        Show();
        return await dialog.ShowAsync() == ContentDialogResult.Primary && list.SelectedIndex >= 0 ? found[list.SelectedIndex] : null;

        void Show()
        {
            found = MainViewModel.Matching(choices, search.Text);
            list.ItemsSource = found.Select(c => c.Text).ToList();
            list.SelectedIndex = found.Count > 0 ? 0 : -1;
            list.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            none.Visibility = found.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = found.Count > 0;
        }
    }
}
