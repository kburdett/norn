using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Norn.App.ViewModels;

/// <summary>One change in the session's undo history: what it was, when, and how to put it back.</summary>
public sealed partial class UndoEntryViewModel(string description, DateTimeOffset at, long? itemId, Func<Task> undo) : ObservableObject
{
    /// <summary>"Completed “Pay water bill” (next due Dec 9)".</summary>
    public string Description { get; } = description;

    public string TimeText { get; } = at.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

    /// <summary>The task it changed, if one (to refresh the detail pane after undoing).</summary>
    public long? ItemId { get; } = itemId;

    internal Func<Task> Undo { get; } = undo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial bool IsUndone { get; set; }

    /// <summary>"Undone", once it has been.</summary>
    public string StateText => IsUndone ? "Undone" : "";

    public override string ToString() => IsUndone ? $"{Description}, undone" : Description;
}
