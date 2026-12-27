using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Norn.App.ViewModels;

namespace Norn.App;

/// <summary>A list's menu: "⋯" beside its name, or a right-click on it in the sidebar.</summary>
public sealed partial class MainWindow
{
    private void OnListMenuClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ManagedList is { } list) ListMenu(list).ShowAt((FrameworkElement)sender);
    }

    private MenuFlyout ListMenu(TaskListViewModel list)
    {
        MenuFlyout menu = new();
        if (!list.IsReadOnly)
        {
            menu.Items.Add(MenuItem("Edit list…", "\uE70F", "", () => WithListAsync(() => ListCommands.EditAsync(Content.XamlRoot, ViewModel, list))));
            menu.Items.Add(MenuItem("Delete list…", "\uE74D", "", () => WithListAsync(() => ListCommands.DeleteAsync(Content.XamlRoot, ViewModel, list))));
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        menu.Items.Add(MenuItem("New list…", "\uE710", "", () => AddListAsync(list.AccountId)));
        return menu;
    }

    private Task AddListAsync(long accountId) => WithListAsync(async () =>
    {
        if (await ListCommands.NewAsync(Content.XamlRoot, ViewModel, accountId) is not { } list) return;
        SearchBox.Text = "";
        await DisplayAsync(new TaskView.List(list));
    });

    /// <summary>Saves what's being typed in the detail pane first, as the dialog takes the focus.</summary>
    private async Task WithListAsync(Func<Task> action)
    {
        await CommitFocusedFieldAsync();
        await action();
    }
}
