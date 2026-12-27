using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.App.ViewModels;

/// <summary>Adding tasks from a line of text (design: "Quick add syntax").</summary>
public sealed partial class MainViewModel
{
    // ---- Quick add (design: "Quick add syntax") ----

    /// <summary>What's typed in the quick add box.</summary>
    [ObservableProperty]
    public partial string QuickAddText { get; set; } = "";

    /// <summary>What Norn understood, and where the task will go: "Due Fri, Dec 4 · %Errands → Inbox".</summary>
    [ObservableProperty]
    public partial string QuickAddPreview { get; set; } = "";

    /// <summary>There's a list to add to (some account has a writable list).</summary>
    public bool CanQuickAdd => Lists.Any(l => !l.IsReadOnly);

    partial void OnQuickAddTextChanged(string value) => QuickAddPreview = PreviewFor(value);

    private string PreviewFor(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        (QuickAddResult fields, TaskListViewModel? list) = ResolveQuickAdd(text);
        string understood = QuickAdd.Describe(fields, Today, CultureInfo.CurrentCulture);
        string target = list is null ? "No list to add to" : $"→ {list.Name}";
        return understood.Length == 0 ? target : $"{understood}  {target}";
    }

    /// <summary>The time now, on this computer's clock.</summary>
    public DateTimeOffset Now => _clock.GetLocalNow();

    private DateOnly Today => DateOnly.FromDateTime(Now.DateTime);

    /// <summary>
    /// Parses quick add text and picks its list: the one named with #List, else the list being
    /// viewed, else the default one from Settings, else the first writable one. In Today, a task with no date is due today; in a
    /// category's view, or in Focus, it gets that category.
    /// </summary>
    private (QuickAddResult Fields, TaskListViewModel? List) ResolveQuickAdd(string text)
    {
        List<TaskListViewModel> writable = Lists.Where(l => !l.IsReadOnly).ToList();
        QuickAddResult fields = QuickAdd.Parse(text, Today, writable.Select(l => l.Name).Distinct(StringComparer.Ordinal).ToList());

        if (fields.Due is null && CurrentView is TaskView.Smart(SmartList.Today))
            fields = fields with { Due = new TaskDate(Today) }; // a repeating task always has a date already
        string? category = CurrentView switch
        {
            TaskView.Category(var name) => name,
            TaskView.Smart(SmartList.Focus) => Focus.Category,
            _ => null,
        };
        if (category is not null && !fields.Categories.Contains(category, StringComparer.OrdinalIgnoreCase))
            fields = fields with { Categories = (string[])[.. fields.Categories, category] };

        TaskListViewModel? list = fields.List is { } named ? writable.FirstOrDefault(l => l.Name.Equals(named, StringComparison.OrdinalIgnoreCase))
            : CurrentView is TaskView.List(var id) ? writable.FirstOrDefault(l => l.Id == id)
            : null;
        return (fields, list ?? writable.FirstOrDefault(l => l.Id == _settings.DefaultListId) ?? writable.FirstOrDefault());
    }

    /// <summary>
    /// Enter in the quick add box: adds the task, and asks for a sync soon. The box is cleared at
    /// once, so a second Enter doesn't add it again and the next task can be typed while this one saves.
    /// </summary>
    public async Task QuickAddAsync()
    {
        string text = QuickAddText;
        if (string.IsNullOrWhiteSpace(text)) return;
        (QuickAddResult fields, TaskListViewModel? list) = ResolveQuickAdd(text);
        if (list is null || fields.Title.Length == 0)
        {
            QuickAddPreview = list is null ? "No list to add to" : "Add a title as well";
            return;
        }

        string? uid = null;
        QuickAddText = "";
        try
        {
            string zone = LocalTimes.IanaId(_clock.LocalTimeZone);
            if (await EditAsync(0, "Couldn't add the task", async _ => uid = await Accounts.AddTaskAsync(list.Id, fields, zone), fromList: false)
                && uid is { } added) Record($"Added “{fields.Title}” to {list.Name}", null, () => Accounts.DeleteByUidAsync(added));
        }
        finally
        {
            // Not saved: what was typed comes back, unless something else has been typed since.
            if (uid is null && !_detached && QuickAddText.Length == 0) QuickAddText = text;
        }
    }
}
