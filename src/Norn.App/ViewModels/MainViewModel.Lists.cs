using CommunityToolkit.Mvvm.ComponentModel;
using Norn.Data;
using Norn.Sync;
using Norn.Sync.CalDav;

namespace Norn.App.ViewModels;

/// <summary>Making, changing and deleting lists (design: "Managing lists").</summary>
public sealed partial class MainViewModel
{
    /// <summary>The list shown, if it can be changed: the "⋯" beside its name is for it.</summary>
    [ObservableProperty]
    public partial TaskListViewModel? ManagedList { get; private set; }

    /// <summary>A list was made: show it.</summary>
    /// <param name="listId">Null if it arrives with the next sync.</param>
    /// <returns>Whether it's here to be shown.</returns>
    public async Task<bool> OnListCreatedAsync(long? listId, string name)
    {
        if (_detached) return false;
        if (listId is null) _scheduler.Request(SyncTrigger.Manual);
        await LoadAsync();
        if (_detached) return false;
        ShowStatus(NoticeSeverity.Success, "List added", listId is null ? $"{name} will show up after the next sync." : $"{name} is on the server too.");
        return Lists.Any(l => l.Id == listId);
    }

    /// <summary>A list's name or color was changed.</summary>
    public async Task OnListEditedAsync()
    {
        if (_detached) return;
        await LoadAsync();
        if (!_detached) RefreshDetail(); // the pane names its task's list
    }

    /// <summary>How many tasks go with a list, done ones included.</summary>
    public int CountTasksIn(long listId) => _store.GetListContents(listId).Tasks;

    /// <summary>Deletes a list and its tasks, from the server too, or says why not.</summary>
    /// <param name="knownTasks">How many tasks the user was told go with it.</param>
    public async Task DeleteListAsync(TaskListViewModel list, int knownTasks)
    {
        ArgumentNullException.ThrowIfNull(list);
        IsSyncing = true;
        _isSynced = false;
        SyncStatusText = $"Deleting {list.Name}…";
        string? error = null;
        try
        {
            await Accounts.DeleteListAsync(list.AccountId, list.Id, knownTasks);
        }
        catch (CalDavException ex)
        {
            error = ex.Message;
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            LogEditFailure(0, ex);
            error = ex.Message;
        }
        finally
        {
            if (!_detached) IsSyncing = false;
        }
        if (_detached) return;
        // The next sync says how things stand, as this one was cut short.
        _scheduler.Request(SyncTrigger.LocalChange);
        await LoadAsync();
        if (_detached) return;
        if (error is null) ShowStatus(NoticeSeverity.Success, "List deleted", $"{list.Name} was deleted with its tasks.");
        else ShowStatus(NoticeSeverity.Error, $"Couldn't delete {list.Name}", error);
    }
}
