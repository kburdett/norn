using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>One change an AI agent made, in the agent activity feed (design: "Huginn").</summary>
public sealed partial class AgentActivityRowViewModel : ObservableObject
{
    public AgentActivityRowViewModel(AgentActivity entry, DateTimeOffset now, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Id = entry.Id;
        Description = entry.Description;
        DateTimeOffset at = entry.At.ToLocalTime();
        DateOnly day = DateOnly.FromDateTime(at.DateTime);
        DateOnly today = DateOnly.FromDateTime(now.DateTime);
        string when = day == today ? at.ToString("t", culture)
            : day == today.AddDays(-1) ? $"Yesterday {at.ToString("t", culture)}"
            : at.ToString(at.Year == now.Year ? "MMM d, t" : "MMM d yyyy, t", culture);
        Header = $"{entry.Client} · {when}";
        IsUndone = entry.UndoneAt is not null;
    }

    public long Id { get; }

    /// <summary>"Added “Book dentist” to Personal".</summary>
    public string Description { get; }

    /// <summary>"Claude Code · 10:42".</summary>
    public string Header { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUndo))]
    [NotifyPropertyChangedFor(nameof(AutomationName))]
    public partial bool IsUndone { get; set; }

    public bool CanUndo => !IsUndone;

    public string UndoName => $"Undo: {Description}";

    /// <summary>What a screen reader says for the entry; changes when it's undone.</summary>
    public string AutomationName => ToString();

    public override string ToString() => IsUndone ? $"{Header}: {Description}, undone" : $"{Header}: {Description}";
}
