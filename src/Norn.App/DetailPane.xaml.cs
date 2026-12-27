using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Core.Tasks;
using Windows.Foundation;
using Windows.UI.Text;
using VirtualKey = Windows.System.VirtualKey;

namespace Norn.App;

/// <summary>The open task's details (design: "Detail pane"). The window places it, and closes it.</summary>
public sealed partial class DetailPane : UserControl
{
    public DetailPane()
    {
        InitializeComponent();
        // Even when handled: text that can be selected marks its taps so.
        NotesFrame.AddHandler(TappedEvent, new TappedEventHandler(OnNotesTapped), handledEventsToo: true);
    }

    /// <summary>Set by <see cref="Attach"/>, before the pane is ever shown.</summary>
    public MainViewModel ViewModel { get; private set; } = null!;

    /// <summary>The close button, or Esc.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>The "⋯" button: the window answers with <see cref="ShowMenu"/>.</summary>
    public event EventHandler? MenuRequested;

    /// <summary>A right-click on a subtask (also Shift+F10, the Menu key, or press and hold): the window shows its menu.</summary>
    public event EventHandler<SubtaskMenuRequest>? SubtaskMenuRequested;

    /// <summary>"Delete task": the window asks first.</summary>
    public event EventHandler? DeleteRequested;

    /// <summary>The pane went to its task's parent, or a subtask.</summary>
    public event EventHandler? TaskOpened;

    public void Attach(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.IsTypingInDetail = IsTyping;
        viewModel.SaveTypedAsync = SaveTypedAsync;
    }

    /// <summary>Saves the boxes' text to <paramref name="leaving"/>, whose task they still show.</summary>
    private async Task SaveTypedAsync(TaskDetailViewModel leaving)
    {
        (string title, string notes) = (DetailTitle.Text, NotesBox.Text); // now: they're refilled while the first saves
        bool notesTyped = leaving.IsEditingNotes && leaving.IsNewDescription(notes);
        if (leaving.IsNewTitle(title)) await leaving.CommitTitleAsync(title);
        if (notesTyped) await leaving.CommitDescriptionAsync(notes);
    }

    /// <summary>The title has been changed and not saved yet, or the notes' box has the focus.</summary>
    private bool IsTyping()
    {
        if (ViewModel.Detail is not { IsEditable: true } detail || XamlRoot is not { } root) return false;
        if (_notesMenu is not null) return true;
        object? focused = FocusManager.GetFocusedElement(root);
        return ReferenceEquals(focused, NotesBox) || (ReferenceEquals(focused, DetailTitle) && detail.IsNewTitle(DetailTitle.Text));
    }

    /// <summary>Over the task list, the pane hides what's behind it and has a shadow; beside it, neither.</summary>
    public void ShowOverList(bool over)
    {
        DetailBacking.Visibility = over ? Visibility.Visible : Visibility.Collapsed;
        Pane.Translation = new Vector3(0, 0, over ? 32 : 0);
    }

    public void FocusTitle(FocusState how) => DetailTitle.Focus(how);

    public void FocusCloseButton() => DetailCloseButton.Focus(FocusState.Programmatic);

    public void ShowMenu(MenuFlyout menu)
    {
        ArgumentNullException.ThrowIfNull(menu);
        menu.ShowAt(DetailMenuButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    public void FocusMenuButton() => DetailMenuButton.Focus(FocusState.Programmatic);

    /// <summary>
    /// Saves what's being typed in the pane. For switching views without moving focus (a shortcut,
    /// a reminder): that can close the pane, and its boxes otherwise save only when focus leaves them.
    /// </summary>
    /// <returns>Whether a box had the focus, which should now move elsewhere.</returns>
    public async Task<bool> CommitFocusedFieldAsync()
    {
        if (ViewModel.Detail is not { IsEditable: true } detail || XamlRoot is not { } root) return false;
        object? focused = FocusManager.GetFocusedElement(root);
        if (ReferenceEquals(focused, DetailTitle)) await detail.CommitTitleAsync(DetailTitle.Text);
        else if (ReferenceEquals(focused, NotesBox)) await detail.CommitDescriptionAsync(NotesBox.Text, keepEditing: false);
        else return false;
        return true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnMenuClick(object sender, RoutedEventArgs e) => MenuRequested?.Invoke(this, EventArgs.Empty);

    private void OnEscape(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e) => DeleteRequested?.Invoke(this, EventArgs.Empty);

    private async void OnDetailTitleLostFocus(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is not { } detail || sender is not TextBox box) return;
        await detail.CommitTitleAsync(box.Text);
        ViewModel.ShowStaleDetail();
    }

    private async void OnDetailTitleKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || ViewModel.Detail is not { } detail || sender is not TextBox box) return;
        e.Handled = true;
        await detail.CommitTitleAsync(box.Text);
        ViewModel.ShowStaleDetail();
    }

    // ---- List ----

    /// <summary>
    /// Choosing another list moves the task. Changes that just reflect the pane's task (the picker
    /// being filled or reselected) select its current list, and are ignored.
    /// </summary>
    private async void OnListPickerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.Detail is not { } pane || ListPicker.SelectedItem is not TaskListViewModel target) return;
        if (pane.ListIndex >= 0 && pane.ListIndex < pane.MoveTargets.Count && pane.MoveTargets[pane.ListIndex].Id == target.Id) return;
        await ViewModel.MoveTaskAsync(pane.ItemId, pane.Title, target.Id, fromList: false);
    }

    // ---- Parent and subtasks ----

    private void OnPaneParentClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.PaneParent is { } parent) Open(parent.ItemId);
    }

    private void OnSubtaskClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TaskRowViewModel row) Open(row.ItemId);
    }

    private void Open(long itemId)
    {
        ViewModel.OpenDetail(itemId);
        TaskOpened?.Invoke(this, EventArgs.Empty);
        FocusTitle(FocusState.Programmatic); // the link that had it is gone
    }

    private void OnSubtaskSortChosen(object? sender, TaskSort sort) => ViewModel.SortSubtasks(sort);

    private async void OnSubtaskCheckClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskRowViewModel row) return;
        if (sender is Control control) control.IsEnabled = false; // no double toggles while it saves
        await ViewModel.ToggleCompletedAsync(row, fromList: false);
        FocusSubtask(row.ItemId);
    }

    private void OnSubtaskContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.OriginalSource is not FrameworkElement { DataContext: TaskRowViewModel row } element) return;
        args.Handled = true;
        FlyoutShowOptions where = new();
        if (args.TryGetPosition(element, out Point at)) where.Position = at; // none from the keyboard: beside the row
        SubtaskMenuRequested?.Invoke(this, new SubtaskMenuRequest(row, element, where));
    }

    /// <summary>Goes to a subtask, as a click on its name does.</summary>
    public void OpenSubtask(TaskRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        Open(row.ItemId);
    }

    /// <summary>After an edit replaced its row: the focus goes back to a subtask, or if it's gone, to the box for a new one.</summary>
    public void FocusSubtask(long itemId) =>
        DispatcherQueue.Run(DispatcherQueuePriority.Low, () =>
        {
            SubtaskList.UpdateLayout(); // the new row has no checkbox until it's laid out
            int index = ViewModel.PaneSubtasks.ToList().FindIndex(t => t.ItemId == itemId);
            if (index < 0) SubtaskBox.Focus(FocusState.Programmatic);
            else if (SubtaskList.ContainerFromIndex(index) is { } container && VisualTree.FindCheckBox(container) is { } box)
                box.Focus(FocusState.Programmatic);
        });

    private async void OnSubtaskBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F1)
        {
            e.Handled = true;
            ShowSubtaskHelp(SubtaskHelp.Visibility != Visibility.Visible);
        }
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await ViewModel.AddSubtaskAsync(); // focus stays in the box, ready for the next one
    }

    private void OnSubtaskHelpClick(object sender, RoutedEventArgs e) => ShowSubtaskHelp(SubtaskHelpButton.IsChecked == true);

    private void ShowSubtaskHelp(bool show)
    {
        if (show) QuickAddSyntax.Fill(SubtaskHelp, forSubtask: true);
        SubtaskHelp.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SubtaskHelpButton.IsChecked = show;
        SubtaskBox.Focus(FocusState.Programmatic); // keep typing where you were
    }

    private async void OnAddSubtaskClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.AddSubtaskAsync();
        SubtaskBox.Focus(FocusState.Programmatic);
    }

    // ---- Categories picker ----

    /// <summary>Fills the flyout: a checkbox per category in use (the task's own checked), task's first.</summary>
    private void OnCategoriesOpening(object sender, object e)
    {
        CategoryChecks.Children.Clear();
        NewCategoryBox.Text = "";
        if (ViewModel.Detail is not { } detail) return;
        IReadOnlyList<string> mine = detail.CategoryList;
        IEnumerable<string> all = mine.Concat(ViewModel.AllCategoryNames().Where(n => !mine.Contains(n, StringComparer.OrdinalIgnoreCase)));
        foreach (string name in all) AddCategoryCheck(name, isChecked: mine.Contains(name, StringComparer.OrdinalIgnoreCase));
        NoCategoriesText.Visibility = CategoryChecks.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddCategoryCheck(string name, bool isChecked) =>
        CategoryChecks.Children.Add(new CheckBox { Content = name, IsChecked = isChecked });

    /// <summary>A typed category: checks it if it's listed already, else adds it checked.</summary>
    private void AddTypedCategory()
    {
        string name = NewCategoryBox.Text.Trim().Trim(',');
        if (name.Length == 0) return;
        CheckBox? existing = CategoryChecks.Children.OfType<CheckBox>()
            .FirstOrDefault(c => string.Equals(c.Content as string, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) existing.IsChecked = true;
        else AddCategoryCheck(name, isChecked: true);
        NoCategoriesText.Visibility = Visibility.Collapsed;
        NewCategoryBox.Text = "";
    }

    private void OnAddCategoryClick(object sender, RoutedEventArgs e) => AddTypedCategory();

    private void OnNewCategoryKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        AddTypedCategory();
    }

    /// <summary>Saves when the flyout closes: whatever is checked (and anything still typed in the box).</summary>
    private async void OnCategoriesClosed(object sender, object e)
    {
        AddTypedCategory();
        if (ViewModel.Detail is not { IsEditable: true } detail) return;
        List<string> chosen = CategoryChecks.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Content).ToList();
        await detail.CommitCategoryListAsync(chosen);
    }

    // ---- Repeat (design: "Repeat") ----

    private void OnRepeatOpening(object sender, object e)
    {
        if (ViewModel.Detail is not { } detail) return;
        // Windows' own weekdays are numbered as .NET's are, from Sunday.
        DayOfWeek weekStartsOn = (DayOfWeek)(int)Windows.System.UserProfile.GlobalizationPreferences.WeekStartsOn;
        RepeatEditor editor = new(detail.EditRepeat(weekStartsOn), canStop: detail.HasRepeat);
        editor.SaveRequested += async (_, _) =>
        {
            RepeatFlyout.Hide();
            await detail.SaveRepeatAsync(editor.ViewModel);
        };
        editor.StopRequested += async (_, _) =>
        {
            RepeatFlyout.Hide();
            await detail.StopRepeatingAsync();
        };
        RepeatFlyout.Content = editor;
    }

    // ---- Reminders (design: "Reminders") ----

    private void OnRemindersOpening(object sender, object e)
    {
        if (ViewModel.Detail is not { } detail) return;
        ReminderDate.Date = detail.DueDate ?? new DateTimeOffset(ViewModel.Now.Date);
        ReminderTime.SelectedTime = null;
        ReminderAtAdd.IsEnabled = false;
        BuildReminderRows(detail);
    }

    /// <summary>The reminders, each with a remove button, and the quick choices not already set.</summary>
    private void BuildReminderRows(TaskDetailViewModel detail)
    {
        ReminderRows.Children.Clear();
        if (detail.Reminders.Count == 0)
        {
            Brush secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
            ReminderRows.Children.Add(new TextBlock { Text = "No reminders yet.", Foreground = secondary });
        }
        foreach (TaskAlarm reminder in detail.Reminders)
        {
            string text = detail.DescribeReminder(reminder);
            Grid row = new() { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            Button remove = new()
            {
                Content = new FontIcon { Glyph = "", FontSize = 12 }, // Cancel
                Style = (Style)Application.Current.Resources["QuietIconButtonStyle"],
            };
            ToolTipService.SetToolTip(remove, "Remove");
            AutomationProperties.SetName(remove, "Remove reminder: " + text);
            Grid.SetColumn(remove, 1);
            remove.Click += async (_, _) =>
            {
                await detail.RemoveReminderAsync(reminder);
                BuildReminderRows(detail);
            };
            row.Children.Add(remove);
            ReminderRows.Children.Add(row);
        }

        ReminderPresets.Children.Clear();
        foreach (TaskAlarm preset in detail.Presets)
        {
            // Each the flyout's full width, and tall enough that a finger doesn't pick the next one.
            HyperlinkButton add = new()
            {
                Content = detail.DescribeReminder(preset),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MinHeight = 40,
                Margin = new Thickness(-12, 0, -12, 0),
                Padding = new Thickness(12, 0, 12, 0),
            };
            add.Click += async (_, _) =>
            {
                await detail.AddReminderAsync(preset);
                BuildReminderRows(detail);
            };
            ReminderPresets.Children.Add(add);
        }
        ReminderNoDate.Visibility = detail.PresetAnchor is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnReminderAtChanged(object sender, object e) =>
        ReminderAtAdd.IsEnabled = ReminderDate.Date is not null && ReminderTime.SelectedTime is not null;

    private async void OnAddReminderAtClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is not { IsEditable: true } detail || ReminderDate.Date is not { } date || ReminderTime.SelectedTime is not { } time) return;
        await detail.AddReminderAtAsync(DateOnly.FromDateTime(date.Date), TimeOnly.FromTimeSpan(time));
        ReminderTime.SelectedTime = null;
        BuildReminderRows(detail);
    }

    // ---- Location ----

    private void OnLocationOpening(object sender, object e)
    {
        LocationBox.Text = "";
        ShowLocationPreview();
    }

    private void OnLocationOpened(object sender, object e) => LocationBox.Focus(FocusState.Programmatic);

    private void OnLocationTextChanged(object sender, TextChangedEventArgs e) => ShowLocationPreview();

    /// <summary>Shows, as it's typed, what Save would store (or why it can't).</summary>
    private void ShowLocationPreview()
    {
        (GeoPoint? point, string message) = TaskDetailViewModel.ReadLocation(LocationBox.Text);
        LocationPreview.Text = point is null || LocationBox.Text.Trim().Length == 0 ? message : "Will save " + message;
        LocationSave.IsEnabled = point is not null;
    }

    private async void OnLocationKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await SaveLocationAsync();
    }

    private async void OnLocationSaveClick(object sender, RoutedEventArgs e) => await SaveLocationAsync();

    private async Task SaveLocationAsync()
    {
        if (ViewModel.Detail is not { IsEditable: true } detail) return;
        string text = LocationBox.Text;
        if (TaskDetailViewModel.ReadLocation(text).Point is null) return;
        LocationFlyout.Hide();
        await detail.CommitLocationAsync(text);
    }

    private async void OnLocationRemoveClick(object sender, RoutedEventArgs e)
    {
        LocationFlyout.Hide();
        if (ViewModel.Detail is { IsEditable: true } detail) await detail.RemoveLocationAsync();
    }

    private async void OnOpenMapClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail?.MapLink is { } link) await Windows.System.Launcher.LaunchUriAsync(link);
    }

    // ---- Notes ----

    private TaskDetailViewModel? _notesSource;

    /// <summary>Follows the pane's task, redrawing the formatted notes when they change.</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.Detail)) return;
        if (_notesSource is not null) _notesSource.PropertyChanged -= OnDetailPropertyChanged;
        _notesSource = ViewModel.Detail;
        if (_notesSource is not null) _notesSource.PropertyChanged += OnDetailPropertyChanged;
        RenderNotes();
    }

    private void OnDetailPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskDetailViewModel.NoteBlocks)) RenderNotes();
    }

    /// <param name="cursor">Where in the notes, as typed, the cursor goes.</param>
    private void StartEditingNotes(int cursor)
    {
        if (ViewModel.Detail is not { IsEditable: true } detail) return;
        detail.IsEditingNotes = true;
        DispatcherQueue.Run(DispatcherQueuePriority.Low, () =>
        {
            NotesBox.Focus(FocusState.Programmatic);
            NotesBox.Select(Math.Min(cursor, NotesBox.Text.Length), 0);
        });
    }

    private void OnEditNotesClick(object sender, RoutedEventArgs e) => StartEditingNotes(0);

    /// <summary>A click edits the notes, there. Not one on a link, which opens it; and dragging, to select text, isn't a tap.</summary>
    private void OnNotesTapped(object sender, TappedRoutedEventArgs e)
    {
        if (ViewModel.Detail is not { IsEditable: true } detail || NotesView.SelectedText.Length > 0) return;
        Point at = e.GetPosition(NotesView);
        TextPointer? clicked = NotesView.GetPositionFromPoint(at);
        if (clicked is null || IsOnLink(clicked, at)) return;
        NotesView.Select(NotesView.ContentStart, clicked);
        string before = NotesView.SelectedText;
        NotesView.Select(NotesView.ContentStart, NotesView.ContentStart);
        StartEditingNotes(Notes.SourceIndex(NotesBox.Text, before));
    }

    /// <summary>The nearest text to a click beside or below a link can be the link's: that isn't a click on it.</summary>
    private static bool IsOnLink(TextPointer clicked, Point at)
    {
        const double Near = 12; // about a character
        Rect character = clicked.GetCharacterRect(LogicalDirection.Forward);
        if (at.X < character.Left - Near || at.X > character.Right + Near || at.Y < character.Top || at.Y > character.Bottom) return false;
        for (object? element = clicked.Parent; element is TextElement text; element = text.ElementStart.Parent)
        {
            if (text is Hyperlink) return true;
            if (ReferenceEquals(text.ElementStart.Parent, text)) break;
        }
        return false;
    }

    /// <summary>Draws the notes: Markdown blocks and styles, with links that open in their app.</summary>
    private void RenderNotes()
    {
        NotesView.Blocks.Clear();
        if (ViewModel.Detail is not { } detail) return;
        Brush secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        FontFamily mono = new("Cascadia Mono, Consolas");

        foreach (NoteBlock block in detail.NoteBlocks)
        {
            Paragraph paragraph = new() { Margin = new Thickness(0, 0, 0, 6) };
            switch (block.Kind)
            {
                case NoteBlockKind.Heading:
                    paragraph.FontWeight = FontWeights.SemiBold;
                    paragraph.FontSize = block.Level switch { 1 => 20, 2 => 17, _ => 15 };
                    break;
                case NoteBlockKind.ListItem:
                    paragraph.Margin = new Thickness(16 * (block.Level - 1), 0, 0, 2);
                    paragraph.TextIndent = 0;
                    paragraph.Inlines.Add(new Run { Text = block.Marker + " ", Foreground = secondary });
                    break;
                case NoteBlockKind.Quote:
                    paragraph.Margin = new Thickness(12, 0, 0, 6);
                    paragraph.Foreground = secondary;
                    paragraph.FontStyle = FontStyle.Italic;
                    break;
                case NoteBlockKind.Code:
                    paragraph.FontFamily = mono;
                    break;
            }

            foreach (NoteInline inline in block.Inlines)
            {
                if (inline.IsLineBreak)
                {
                    paragraph.Inlines.Add(new LineBreak());
                    continue;
                }
                Run run = TitleText.StyledRun(inline);
                if (inline.Link is { } uri)
                {
                    // Only http(s), mailto and tel get here (Notes.SafeLink); Windows opens each in its app.
                    Hyperlink link = new() { NavigateUri = uri };
                    link.Inlines.Add(run);
                    paragraph.Inlines.Add(link);
                }
                else
                {
                    paragraph.Inlines.Add(run);
                }
            }
            NotesView.Blocks.Add(paragraph);
        }
    }

    private async void OnDetailDescriptionLostFocus(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is not { } detail || sender is not TextBox box) return;

        // The box's own menu (Copy, Paste, spelling) took the focus, and gives it back when it closes. Saving
        // now would lose the selection it acts on.
        if (_notesMenu is not null) return;

        // Switching to another window also raises LostFocus, though the box keeps focus within
        // Norn: save, but stay in the box so editing carries on on return.
        bool stillFocused = ReferenceEquals(FocusManager.GetFocusedElement(box.XamlRoot), box);
        await detail.CommitDescriptionAsync(box.Text, keepEditing: stillFocused);
        ViewModel.ShowStaleDetail();
    }

    /// <summary>The notes' box's own menu, from just before it opens (it isn't open yet when it takes the focus) until it closes.</summary>
    private FlyoutBase? _notesMenu;

    private void OnNotesMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_notesMenu is not null) _notesMenu.Closed -= OnNotesMenuClosed;
        _notesMenu = NotesBox.ContextFlyout;
        if (_notesMenu is not null) _notesMenu.Closed += OnNotesMenuClosed;
    }

    /// <summary>Back to typing; or if the focus went elsewhere, this is where it left the box.</summary>
    private void OnNotesMenuClosed(object? sender, object e)
    {
        if (_notesMenu is not null) _notesMenu.Closed -= OnNotesMenuClosed;
        _notesMenu = null;
        DispatcherQueue.Run(DispatcherQueuePriority.Low, () =>
        {
            if (ViewModel.Detail is not { IsEditingNotes: true } || NotesBox.XamlRoot is not { } root) return;
            if (!ReferenceEquals(FocusManager.GetFocusedElement(root), NotesBox)) OnDetailDescriptionLostFocus(NotesBox, new RoutedEventArgs());
        });
    }

    private async void OnPriorityChecked(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is { } detail && sender is RadioButton { Tag: string tag } && int.TryParse(tag, CultureInfo.InvariantCulture, out int level))
            await detail.CommitPriorityAsync(level);
    }

    /// <summary>Set while a calendar's selection is set from the task (not the user picking a day).</summary>
    private bool _syncingCalendar;

    /// <summary>Before a date flyout opens, its calendar shows the task's date (and its month).</summary>
    private void OnDateFlyoutOpening(object sender, object e)
    {
        if (ViewModel.Detail is not { } detail) return;
        if (ReferenceEquals(sender, StartFlyout))
        {
            ShowInCalendar(StartCalendar, detail.StartDate);
            return;
        }
        ShowInCalendar(DueCalendar, detail.DueDate);
        ToolTipService.SetToolTip(DueNextWeek, detail.NextWeek.ToString("dddd, MMMM d", CultureInfo.CurrentCulture));
    }

    private void ShowInCalendar(CalendarView calendar, DateTimeOffset? date)
    {
        _syncingCalendar = true;
        try
        {
            calendar.FirstDayOfWeek = Windows.System.UserProfile.GlobalizationPreferences.WeekStartsOn;
            calendar.SelectedDates.Clear();
            if (date is { } d) calendar.SelectedDates.Add(d);
            calendar.SetDisplayDate(date ?? ViewModel.Now);
        }
        finally
        {
            _syncingCalendar = false;
        }
    }

    private async void OnDueTodayClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is { } detail) await MoveDueAsync(detail, detail.Today);
    }

    private async void OnDueTomorrowClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is { } detail) await MoveDueAsync(detail, detail.Tomorrow);
    }

    private async void OnDueNextWeekClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is { } detail) await MoveDueAsync(detail, detail.NextWeek);
    }

    private async Task MoveDueAsync(TaskDetailViewModel detail, DateOnly day)
    {
        Task saving = detail.MoveDueToAsync(day);
        ShowInCalendar(DueCalendar, detail.DueDate); // set already; saving takes a moment longer
        await saving;
    }

    private async void OnStartAtDueClick(object sender, RoutedEventArgs e) => await MoveStartAsync(d => d.StartWhenDueAsync());

    private async void OnStartDayBeforeClick(object sender, RoutedEventArgs e) => await MoveStartAsync(d => d.StartDayBeforeAsync());

    private async void OnStartTodayClick(object sender, RoutedEventArgs e) => await MoveStartAsync(d => d.StartTodayAsync());

    private async Task MoveStartAsync(Func<TaskDetailViewModel, Task> move)
    {
        if (ViewModel.Detail is not { } detail) return;
        Task saving = move(detail);
        ShowInCalendar(StartCalendar, detail.StartDate); // set already; saving takes a moment longer
        await saving;
    }

    private void OnDueDoneClick(object sender, RoutedEventArgs e) => DueFlyout.Hide();

    private void OnStartDoneClick(object sender, RoutedEventArgs e) => StartFlyout.Hide();

    // Only an added date counts: picking a day also reports the old one as removed, which isn't
    // a request to clear it ("No … date" does that).
    private async void OnDueCalendarChanged(CalendarView sender, CalendarViewSelectedDatesChangedEventArgs args)
    {
        if (!_syncingCalendar && args.AddedDates.Count > 0 && ViewModel.Detail is { } detail)
            await detail.PickDueDateAsync(args.AddedDates[0]);
    }

    private async void OnStartCalendarChanged(CalendarView sender, CalendarViewSelectedDatesChangedEventArgs args)
    {
        if (!_syncingCalendar && args.AddedDates.Count > 0 && ViewModel.Detail is { } detail)
            await detail.PickStartDateAsync(args.AddedDates[0]);
    }

    private async void OnDueTimeChanged(TimePicker sender, TimePickerSelectedValueChangedEventArgs args)
    {
        if (ViewModel.Detail is { } detail) await detail.PickDueTimeAsync(args.NewTime);
    }

    private async void OnStartTimeChanged(TimePicker sender, TimePickerSelectedValueChangedEventArgs args)
    {
        if (ViewModel.Detail is { } detail) await detail.PickStartTimeAsync(args.NewTime);
    }
}

/// <summary>A subtask's menu was asked for in the pane.</summary>
/// <param name="Element">What it's for, on screen.</param>
/// <param name="Where">Where on it: the pointer, or beside it from the keyboard.</param>
public sealed record SubtaskMenuRequest(TaskRowViewModel Row, FrameworkElement Element, FlyoutShowOptions Where);
