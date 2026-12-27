using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Norn.App.ViewModels;

namespace Norn.App;

/// <summary>Making, changing and deleting a list, with the dialogs for it (design: "Managing lists").</summary>
internal static class ListCommands
{
    /// <returns>The new list's ID; null if there's none to show, now or yet.</returns>
    public static async Task<long?> NewAsync(XamlRoot root, MainViewModel main, long accountId)
    {
        long? id = null;
        string? saved = null;
        string suggested = ListColors.All[ListColors.Suggest(main.Lists.Select(l => l.Color))].Value;
        ListDialog dialog = new("New list", "Add", "", suggested, async (name, color) =>
        {
            id = await main.Accounts.CreateListAsync(accountId, name, color ?? suggested);
            saved = name;
        });
        dialog.XamlRoot = root;
        await dialog.ShowAsync();
        return saved is not null && await main.OnListCreatedAsync(id, saved) ? id : null;
    }

    public static async Task EditAsync(XamlRoot root, MainViewModel main, TaskListViewModel list)
    {
        bool saved = false;
        ListDialog dialog = new("Edit list", "Save", list.Name, list.Color, async (name, color) =>
        {
            await main.Accounts.UpdateListAsync(list.AccountId, list.Id, name, color);
            saved = true;
        });
        dialog.XamlRoot = root;
        await dialog.ShowAsync();
        if (saved) await main.OnListEditedAsync();
    }

    /// <summary>Asks first, saying how many tasks go: this one can't be undone.</summary>
    public static async Task DeleteAsync(XamlRoot root, MainViewModel main, TaskListViewModel list)
    {
        int tasks = main.CountTasksIn(list.Id);
        string what = tasks == 0 ? "It has no tasks." : $"{Phrases.Count(tasks, "task")} will be deleted with it, completed ones included.";
        if (await ConfirmDialog.AskAsync(root, $"Delete “{list.Name}”?",
            $"{what} The list goes from the server and your other devices too, for everyone it's shared with. Norn can't undo this.", "Delete list"))
        {
            await main.DeleteListAsync(list, tasks);
        }
    }
}
