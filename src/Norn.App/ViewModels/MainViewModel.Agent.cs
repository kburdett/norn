using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Norn.App.Services;
using Norn.Sync;

namespace Norn.App.ViewModels;

/// <summary>What AI agents changed (design: "Huginn", safety rules).</summary>
public sealed partial class MainViewModel
{
    // ---- Agent activity (design: "Huginn", safety rules) ----

    /// <summary>The feed's entries, newest first; loaded when it opens.</summary>
    public ObservableCollection<AgentActivityRowViewModel> AgentActivity { get; } = [];

    /// <summary>Agent changes not seen in the feed yet (the status bar's badge).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnseenAgentActivity))]
    public partial int UnseenAgentActivity { get; set; }

    public bool HasUnseenAgentActivity => UnseenAgentActivity > 0;

    /// <summary>An agent has changed something (ever): the status bar shows the feed's button.</summary>
    [ObservableProperty]
    public partial bool HasAgentActivity { get; set; }

    /// <summary>
    /// An agent changed tasks (on the UI thread, after the write): show it, as after a sync, and
    /// send it soon.
    /// </summary>
    public void OnAgentChanged() => ShowAgentChangeAsync().Forget();

    private async Task ShowAgentChangeAsync()
    {
        if (_detached) return;
        _scheduler.Request(SyncTrigger.LocalChange);
        await LoadAsync(); // also updates the feed's badge
        if (_detached) return;
        RefreshDetail();
        if (_agentActivityOpen) await OpenAgentActivityAsync(); // showing it: it's seen
    }

    private bool _agentActivityOpen;

    public void CloseAgentActivity() => _agentActivityOpen = false;

    /// <summary>The feed opened: show its entries, and count them as seen.</summary>
    public async Task OpenAgentActivityAsync()
    {
        _agentActivityOpen = true;
        LoadAgentActivity();
        if (UnseenAgentActivity == 0) return;
        UnseenAgentActivity = 0;
        await Accounts.MarkAgentActivitySeenAsync();
        if (_detached) return;
        // A read from before they were marked would bring the badge back: drop one still under
        // way, and clear what one that just finished set.
        _asked++;
        UnseenAgentActivity = 0;
    }

    private void LoadAgentActivity()
    {
        DateTimeOffset now = _clock.GetLocalNow();
        List<AgentActivityRowViewModel> rows = _store.GetAgentActivity().Select(e => new AgentActivityRowViewModel(e, now, CultureInfo.CurrentCulture)).ToList();
        AgentActivity.Clear();
        foreach (AgentActivityRowViewModel row in rows) AgentActivity.Add(row);
    }

    /// <summary>An entry's Undo: refused (with the reason shown) if a task it touched changed since.</summary>
    public async Task UndoAgentActivityAsync(AgentActivityRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        try
        {
            await Accounts.UndoAgentActivityAsync(row.Id);
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            LogEditFailure(0, ex);
            if (_detached) return;
            ShowStatus(ex is InvalidOperationException ? NoticeSeverity.Warning : NoticeSeverity.Error, "Couldn't undo that", ex.Message);
            return;
        }
        row.IsUndone = true;
        if (_detached) return;
        _scheduler.Request(SyncTrigger.LocalChange);
        await LoadAsync();
        if (!_detached) RefreshDetail();
    }
}
