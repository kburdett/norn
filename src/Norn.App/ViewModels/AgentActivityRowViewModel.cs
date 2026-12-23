using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>One change an AI agent made, in the agent activity feed (design: "Huginn").</summary>
public sealed partial class AgentActivityRowViewModel : ObservableObject
{
    public AgentActivityRowViewModel(AgentActivity entry, TimeProvider clock, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(clock);
        Id = entry.Id;
        Description = entry.Description;
        DateTimeOffset now = clock.GetLocalNow();
        DateTimeOffset at = TimeZoneInfo.ConvertTime(entry.At, clock.LocalTimeZone);
        DateOnly day = DateOnly.FromDateTime(at.DateTime);
        DateOnly today = DateOnly.FromDateTime(now.DateTime);
        string time = at.ToString("t", culture); // on its own: within a longer format, "t" is just the A or P of AM and PM
        string when = day == today ? time
            : day == today.AddDays(-1) ? $"Yesterday {time}"
            : $"{at.ToString(at.Year == now.Year ? "MMM d" : "MMM d yyyy", culture)}, {time}";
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
