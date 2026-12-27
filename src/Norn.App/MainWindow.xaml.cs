using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Norn.Agent;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Core.Tasks;
using Windows.UI.Text;
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace Norn.App;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherQueueTimer _searchDelay;

    public MainWindow(MainViewModel viewModel, UpdateViewModel updates, AppSettings settings)
    {
        ViewModel = viewModel;
        _updates = updates;
        _settings = settings;
        InitializeComponent();
        Sidebar.Attach(viewModel, settings);
        DetailPane.Attach(viewModel);
        StatusBar.Attach(viewModel);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(AppPaths.Icon); // the taskbar's and Alt+Tab's

        // Search as you type, a moment after the typing stops.
        _searchDelay = DispatcherQueue.CreateTimer();
        _searchDelay.Interval = TimeSpan.FromMilliseconds(250);
        _searchDelay.IsRepeating = false;
        _searchDelay.OnTick(RunSearch);

        ViewModel.ListsChanged += (_, _) => OnListsChanged();
        ViewModel.Edited += OnEdited;
        ViewModel.RowsReplaced += (_, _) => ReselectDetailRow();
        TaskList.ContainerContentChanging += OnTaskContainerChanging;
        TitleContent.Loaded += (_, _) => AlignSearchBox();
        TitleContent.SizeChanged += (_, _) => AlignSearchBox(); // the title comes and goes with the window's width
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        if (Content is UIElement root) AddNumberShortcuts(root);

        RestorePlacement();
        if (Content is FrameworkElement frame)
        {
            frame.SizeChanged += (_, _) => ArrangeForWidth();
            frame.Loaded += (_, _) => frame.XamlRoot.Changed += (_, _) => SetSmallestSize(); // moved to a screen with another scale
        }

        // The detail pane's width: remembered between sessions, and never so wide that the task
        // list is squeezed out (see ArrangeDetail).
        DetailSizer.Target = DetailPane;
        DetailSizer.MaximumWidth = () => ContentWidth - ListWidth;
        DetailSizer.Committed += (_, w) =>
        {
            _settings.DetailPaneWidth = w;
            _settings.Save();
        };

        // Shortcuts (Ctrl+N, Ctrl+F, Ctrl+1–9) only reach the window when something in it has
        // focus. Coming back to Norn with nothing focused, focus the task list.
        Activated += (_, e) =>
        {
            MaximizeIfItWas();
            if (e.WindowActivationState == WindowActivationState.Deactivated || Content?.XamlRoot is not { } xamlRoot) return;
            if (FocusManager.GetFocusedElement(xamlRoot) is null) TaskList.Focus(FocusState.Programmatic);
        };
        ViewModel.LoadAsync().Forget(); // the window stays empty, not "no accounts", until it's read
    }

    public MainViewModel ViewModel { get; }

    private readonly AppSettings _settings;
    private readonly UpdateViewModel _updates;

    /// <summary>
    /// Shows the same view as before the reload; on first load, the sidebar's first: Today, unless
    /// it's hidden. On the settings page, it stays there.
    /// </summary>
    private void OnListsChanged()
    {
        Sidebar.Rebuild();
        if (ViewModel.IsSettingsOpen)
        {
            Sidebar.Select(null);
            return;
        }
        TaskView? view = ViewModel.CurrentView;
        if (view is null && ViewModel.HasAccounts && ViewModel.Lists.Count > 0 && Sidebar.Views is [var first, ..]) view = first;
        if (view is not null) DisplayAsync(view).Forget();
    }

    /// <summary>Shows <paramref name="view"/> and selects its sidebar item (none for a search).</summary>
    /// <returns>Whether it's what's shown in the end (see <see cref="MainViewModel.ShowAsync"/>).</returns>
    private Task<bool> DisplayAsync(TaskView view)
    {
        HideSettings();
        Sidebar.Select(view);
        return ViewModel.ShowAsync(view); // also refreshes when the selection didn't change
    }

    private void OnViewChosen(object? sender, TaskView view)
    {
        HideSettings();
        SearchBox.Text = ""; // picking a list leaves the search
        ViewModel.ShowAsync(view).Forget();
    }

    private void OnSettingsChosen(object? sender, EventArgs e) => ShowSettings();

    /// <summary>Puts the settings page in the task view's place.</summary>
    private void ShowSettings()
    {
        if (ViewModel.IsSettingsOpen) return;
        ViewModel.OpenSettings();
        SettingsHost.Content = new SettingsPage(ViewModel.Settings!, ViewModel, _updates);
        SettingsHost.Visibility = Visibility.Visible;
        TaskViewGrid.Visibility = Visibility.Collapsed;
        Sidebar.SelectSettings();
    }

    // ---- Reminders ----

    /// <summary>Brings the window to the front (a reminder was clicked), restoring it if minimized.</summary>
    public void BringToFront()
    {
        if (_presenter.State == OverlappedPresenterState.Minimized) _presenter.Restore();
        AppWindow.Show();
        Activate();
    }

    private bool _askingForAgent;

    /// <summary>
    /// Asks the user to allow an agent's delete or bulk change (design: "Huginn", safety rules):
    /// the window comes forward with a dialog worded by Norn, defaulting to "Don't allow". Waits
    /// while another dialog is open (only one can be); cancelling withdraws the dialog.
    /// </summary>
    public async Task<bool> ConfirmAgentAsync(AgentConfirmation request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        BringToFront();
        while (_askingForAgent || VisualTreeHelper.GetOpenPopupsForXamlRoot(Content.XamlRoot).Any(p => p.Child is ContentDialog))
            await Task.Delay(500, cancellationToken);

        StackPanel tasks = new() { Spacing = 4 };
        foreach (string line in request.Tasks) tasks.Children.Add(ConfirmDialog.Text(line));
        StackPanel content = new() { Spacing = 12 };
        content.Children.Add(ConfirmDialog.Text(request.Message));
        content.Children.Add(new ScrollViewer { Content = tasks, MaxHeight = 280 });
        ContentDialog dialog = ConfirmDialog.Create(Content.XamlRoot, request.Title, content, request.Action, cancel: "Don't allow");
        _askingForAgent = true;
        try
        {
            using CancellationTokenRegistration withdraw = cancellationToken.Register(() => DispatcherQueue.Run(dialog.Hide));
            ContentDialogResult answer = await dialog.ShowAsync();
            cancellationToken.ThrowIfCancellationRequested();
            return answer == ContentDialogResult.Primary;
        }
        finally
        {
            _askingForAgent = false;
        }
    }

    /// <summary>Opens a task from its reminder: its list, with the task selected in the detail pane.</summary>
    public void ShowTask(string uid) => ShowTaskAsync(uid).Forget();

    private async Task ShowTaskAsync(string uid)
    {
        BringToFront();
        if (ViewModel.FindTask(uid) is not { } task) return;
        await CommitFocusedFieldAsync();
        SearchBox.Text = "";
        // Opened once its list is shown: right after launch, the lists are still being read.
        if (!await DisplayAsync(new TaskView.List(task.ListId))) return;
        ViewModel.OpenDetail(task.ItemId);
        ReselectDetailRow();
    }

    /// <summary>The tray menu's "Add a task…": the window, with quick add open (once it's laid out).</summary>
    public void ShowQuickAddFromTray()
    {
        BringToFront();
        if (ViewModel.CanQuickAdd) DispatcherQueue.Run(DispatcherQueuePriority.Low, ShowQuickAdd);
    }

    /// <summary>The grouped "missed while closed" reminder opens Today.</summary>
    public void ShowToday() => ShowTodayAsync().Forget();

    private async Task ShowTodayAsync()
    {
        BringToFront();
        await CommitFocusedFieldAsync();
        SearchBox.Text = "";
        await DisplayAsync(new TaskView.Smart(SmartList.Today));
    }

    /// <summary>The update notification was clicked: Settings, at About, installing the update if that's what was asked.</summary>
    public async Task ShowUpdateAsync(bool install)
    {
        BringToFront();
        await CommitFocusedFieldAsync();
        ShowSettings();
        (SettingsHost.Content as SettingsPage)?.ShowAbout();
        if (install) await _updates.InstallFromNotificationAsync();
    }

    /// <summary>Back to the task view (choosing a list, a shortcut, or a search).</summary>
    private void HideSettings()
    {
        if (!ViewModel.IsSettingsOpen) return;
        ViewModel.CloseSettings();
        SettingsHost.Content = null;
        SettingsHost.Visibility = Visibility.Collapsed;
        ArrangeDetail(); // shows the task view again
        Sidebar.DeselectSettings();
        // Settings such as the map provider change how the pane shows its task: rebuild it.
        if (ViewModel.Detail is { } detail) ViewModel.OpenDetail(detail.ItemId);
    }

    private async void OnAddAccountClick(object sender, RoutedEventArgs e) => await AddAccountAsync();

    // ---- Title bar and sidebar ----

    private void OnSidebarResized(object? sender, EventArgs e)
    {
        AlignSearchBox();
        ArrangeDetail(); // more or less room for it
    }

    private void OnTitleBarSizeChanged(object sender, SizeChangedEventArgs e) => AlignSearchBox();

    /// <summary>
    /// Starts the search box where the sidebar ends: its left margin makes up the difference
    /// between where the title bar puts its content and the sidebar's current width.
    /// </summary>
    private void AlignSearchBox()
    {
        if (Content is not UIElement root || !TitleContent.IsLoaded) return;
        double paneWidth = WindowWidth - ContentWidth;
        double left = TitleContent.TransformToVisual(root).TransformPoint(default).X - TitleContent.Margin.Left;
        TitleContent.Margin = new Thickness(Math.Max(0, paneWidth - left), 0, 4, 0);
    }

    // ---- Delete, move and keyboard ----

    /// <summary>Asks first: a delete reaches the server, and takes subtasks along.</summary>
    /// <param name="fromList">The list gets the focus afterwards; not for a subtask deleted in the pane.</param>
    private async Task ConfirmAndDeleteAsync(long itemId, string title, bool fromList = true)
    {
        int subtasks = ViewModel.CountSubtasks(itemId);
        string message = $"“{title}” will be deleted here and on the server"
            + (subtasks == 0 ? "." : subtasks == 1 ? ", with its subtask." : $", with its {subtasks} subtasks.");
        if (await ConfirmDialog.AskAsync(Content.XamlRoot, "Delete this task?", message, "Delete")) await ViewModel.DeleteTaskAsync(itemId, title, fromList);
    }

    /// <summary>
    /// The list's keys (design: "Keyboard"): Space completes or unchecks the selected task, Delete
    /// deletes it (after asking), Enter opens it, then goes to its title in the detail pane, and
    /// Left and Right hide and show its subtasks.
    /// </summary>
    private async void OnTaskListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // The row with the focus, which needn't be the selected one: Tab reaches other rows' checkboxes.
        object? item = RowAt(e.OriginalSource).Item ?? TaskList.SelectedItem;
        // A button in a row (Repair, Delete completed) takes Space and Enter itself.
        if (e.Key is VirtualKey.Space or VirtualKey.Enter && e.OriginalSource is ButtonBase and not CheckBox) return;
        if (item is CompletedHeaderRow header)
        {
            switch (e.Key)
            {
                case VirtualKey.Space or VirtualKey.Enter:
                    e.Handled = true;
                    await ToggleCompletedSectionAsync();
                    break;
                case VirtualKey.Delete when header.CanDelete:
                    e.Handled = true;
                    await ConfirmAndDeleteCompletedAsync(header);
                    break;
            }
            return;
        }
        if (item is not TaskRowViewModel row) return;
        switch (e.Key)
        {
            case VirtualKey.Left or VirtualKey.Right when row.HasSubtasks:
                e.Handled = true;
                await SetCollapsedAsync(row, e.Key == VirtualKey.Left, FocusState.Keyboard);
                break;
            case VirtualKey.Space when row.CanToggle:
                e.Handled = true;
                if (e.KeyStatus.WasKeyDown) break; // held down: once is enough
                _editedIndex = Math.Max(0, ViewModel.Tasks.IndexOf(row));
                await ViewModel.ToggleCompletedAsync(row);
                break;
            case VirtualKey.Delete when row.CanToggle:
                e.Handled = true;
                await ConfirmAndDeleteAsync(row.ItemId, row.Title);
                break;
            case VirtualKey.Enter when ViewModel.Detail?.ItemId == row.ItemId: // otherwise Enter opens it (OnTaskClick)
                e.Handled = true;
                DetailPane.FocusTitle(FocusState.Keyboard);
                break;
        }
    }

    // ---- Collapsing ----

    private async void OnCollapseClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TaskRowViewModel row } button)
            await SetCollapsedAsync(row, !row.IsCollapsed, button.FocusState);
    }

    /// <summary>Hides or shows a task's subtasks, keeping the focus on its row, which is rebuilt.</summary>
    private async Task SetCollapsedAsync(TaskRowViewModel row, bool collapsed, FocusState focus)
    {
        await ViewModel.SetCollapsedAsync(row, collapsed);
        // A selected subtask that's hidden now: its parent is selected instead.
        if (!ViewModel.HasDetail && _selectedKey is { } key && ViewModel.Tasks.All(t => t.Key != key))
        {
            _selectedKey = row.Key;
            ReselectDetailRow();
        }
        DispatcherQueue.Run(DispatcherQueuePriority.Low, () =>
        {
            TaskListRow? shown = ViewModel.Tasks.FirstOrDefault(t => t.Key == row.Key);
            if (shown is not null && TaskList.ContainerFromItem(shown) is Control container)
                container.Focus(focus == FocusState.Unfocused ? FocusState.Programmatic : focus);
        });
    }

    // ---- Completed section ----

    private async void OnCompletedToggleClick(object sender, RoutedEventArgs e) => await ToggleCompletedSectionAsync();

    /// <summary>Expands or collapses the section, keeping keyboard focus on its header.</summary>
    private async Task ToggleCompletedSectionAsync()
    {
        await ViewModel.ToggleCompletedSectionAsync();
        DispatcherQueue.Run(DispatcherQueuePriority.Low, () =>
        {
            CompletedHeaderRow? header = ViewModel.Tasks.OfType<CompletedHeaderRow>().FirstOrDefault();
            if (header is not null && TaskList.ContainerFromItem(header) is Control container) container.Focus(FocusState.Keyboard);
        });
    }

    private async void OnDeleteCompletedClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CompletedHeaderRow header) await ConfirmAndDeleteCompletedAsync(header);
    }

    /// <summary>Asks first, with the count: the deletes reach the server (undo puts them back).</summary>
    private async Task ConfirmAndDeleteCompletedAsync(CompletedHeaderRow header)
    {
        string message = Phrases.Count(header.Deletable, "completed task")
            + $" in “{ViewModel.Heading}” will be deleted here and on the server. Open tasks aren't touched.";
        if (!await ConfirmDialog.AskAsync(Content.XamlRoot, "Delete completed tasks?", message, "Delete")) return;
        await ViewModel.DeleteCompletedAsync();
        TaskList.Focus(FocusState.Keyboard);
    }

    /// <summary>Ctrl+1 … Ctrl+9: the sidebar's first nine entries (smart lists, then lists, then categories).</summary>
    private void AddNumberShortcuts(UIElement root)
    {
        for (int n = 1; n <= 9; n++)
        {
            int index = n - 1;
            KeyboardAccelerator accelerator = new() { Modifiers = VirtualKeyModifiers.Control, Key = VirtualKey.Number0 + n };
            accelerator.Invoked += async (_, args) =>
            {
                IReadOnlyList<TaskView> views = Sidebar.Views;
                if (index >= views.Count) return;
                args.Handled = true;
                await CommitFocusedFieldAsync();
                SearchBox.Text = "";
                await DisplayAsync(views[index]);
            };
            root.KeyboardAccelerators.Add(accelerator);
        }
    }

    // ---- Undo ----

    /// <summary>
    /// Ctrl+Z undoes the latest change, except while typing in a text box, where it undoes the
    /// typing, as usual.
    /// </summary>
    private async void OnUndoInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        object? focused = Content?.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        if (focused is TextBox or PasswordBox or RichEditBox) return;
        args.Handled = true;
        await ViewModel.UndoAsync();
    }

    /// <summary>"Undo" beside "Completed …": the notice closes with the next change, so it's always the latest one.</summary>
    private async void OnNoticeUndoClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.UndoAsync();
        TaskList.Focus(FocusState.Programmatic); // the button that had it is gone
    }

    private void OnToastClosed(InfoBar sender, object args)
    {
        if (sender.DataContext is NotificationViewModel notice) ViewModel.DismissToast(notice);
    }

    // ---- Quick add ----

    private void OnNewTaskInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!ViewModel.CanQuickAdd) return;
        args.Handled = true;
        ShowQuickAdd();
    }

    private void OnQuickAddOpened(object sender, object e) => QuickAddBox.Focus(FocusState.Programmatic);

    private void OnQuickAddClick(object sender, RoutedEventArgs e) => ShowQuickAdd();

    /// <summary>Opens quick add under its button, their right edges in line, wherever it was asked for.</summary>
    private void ShowQuickAdd() =>
        QuickAddFlyout.ShowAt(QuickAddButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });

    /// <summary>560 px wide with the flyout's own padding and border (~34 px), or what a small window has room for.</summary>
    private void OnQuickAddOpening(object sender, object e)
    {
        if (Content is FrameworkElement root) QuickAddPanel.Width = Math.Clamp(root.ActualWidth - 32 - 34, 320, 526);
        if (_settings.QuickAddHelpOpen && QuickAddHelp.Visibility != Visibility.Visible)
        {
            BuildQuickAddHelp();
            QuickAddHelp.Visibility = Visibility.Visible;
            QuickAddHelpButton.IsChecked = true;
        }
    }

    /// <summary>
    /// Quick add's syntax help (design: "Quick add syntax"): one row per kind of token, its
    /// examples in a monospace font, and a short note where the examples need one.
    /// </summary>
    private static readonly (string Kind, string[] Examples, string? Note)[] s_quickAddSyntax =
    [
        ("Due", ["today", "tmr", "fri", "next week", "in 3 days", "dec 5", "2026-12-05"], null),
        ("Time", ["5pm", "5:30pm", "at 17:00"], "after a date; alone, it's today"),
        ("Repeat", ["daily", "every 3 days", "every mon, wed", "every weekday"], null),
        ("List", ["#Homelab"], null),
        ("Category", ["%Errands"], null),
        ("Priority", ["p1", "p2", "p3", "p4"], "none, low, medium, high"),
        ("Start", ["{mon}", "{dec 10}"], null),
        ("Reminder", ["!", "!30m", "!2h", "!1d", "!5pm"], "at the due time, that long before, or at a time"),
    ];

    /// <summary>Fills in the help the first time it's shown.</summary>
    private void BuildQuickAddHelp()
    {
        if (QuickAddHelp.Children.Count > 0) return;
        QuickAddHelp.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        QuickAddHelp.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Brush secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        FontFamily mono = new("Cascadia Mono, Consolas");
        Style caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        int row = 0;
        void Add(string kind, TextBlock content)
        {
            QuickAddHelp.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            TextBlock label = new() { Text = kind, Style = caption, Foreground = secondary };
            Grid.SetRow(label, row);
            Grid.SetRow(content, row);
            Grid.SetColumn(content, 1);
            QuickAddHelp.Children.Add(label);
            QuickAddHelp.Children.Add(content);
            row++;
        }
        foreach ((string kind, string[] examples, string? note) in s_quickAddSyntax)
        {
            TextBlock text = new() { Style = caption, TextWrapping = TextWrapping.Wrap };
            for (int i = 0; i < examples.Length; i++)
            {
                if (i > 0) text.Inlines.Add(new Run { Text = "  ·  ", Foreground = secondary });
                text.Inlines.Add(new Run { Text = examples[i], FontFamily = mono });
            }
            if (note is not null) text.Inlines.Add(new Run { Text = $"     {note}", Foreground = secondary });
            // Read as one line by screen readers: "Due: today, tmr, …".
            AutomationProperties.SetName(text,
                $"{kind}: {string.Join(", ", examples)}{(note is null ? "" : $"; {note}")}");
            Add(kind, text);
        }
        Add("Text", new TextBlock
        {
            Style = caption,
            Foreground = secondary,
            TextWrapping = TextWrapping.Wrap,
            Text = "Only the first date counts. Put words in \"quotes\" to keep them in the title.",
        });
    }

    private void OnQuickAddHelpToggled(object sender, RoutedEventArgs e) =>
        ShowQuickAddHelp(QuickAddHelpButton.IsChecked == true);

    private void ShowQuickAddHelp(bool show)
    {
        if (show) BuildQuickAddHelp();
        QuickAddHelp.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (QuickAddHelpButton.IsChecked != show) QuickAddHelpButton.IsChecked = show;
        if (_settings.QuickAddHelpOpen != show)
        {
            _settings.QuickAddHelpOpen = show;
            _settings.Save();
        }
        QuickAddBox.Focus(FocusState.Programmatic); // keep typing where you were
    }

    private async void OnQuickAddAddClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.QuickAddAsync();
        QuickAddBox.Focus(FocusState.Programmatic); // pressed with the keyboard, the button had it
    }

    private async void OnQuickAddKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F1)
        {
            e.Handled = true;
            ShowQuickAddHelp(QuickAddHelp.Visibility != Visibility.Visible);
        }
        else if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await ViewModel.QuickAddAsync(); // focus stays in the box, ready for the next task
        }
        else if (e.Key == VirtualKey.Escape && ViewModel.QuickAddText.Length > 0)
        {
            e.Handled = true;
            ViewModel.QuickAddText = "";
        }
    }

    // ---- Detail pane ----

    /// <summary>Set while the window changes the list's selection itself (not the user picking a task).</summary>
    private bool _reselecting;

    private void OnTaskSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // A refresh replaces the rows, which clears the selection; that doesn't close the pane.
        if (_reselecting || TaskList.SelectedItem is not TaskListRow selected) return;
        _selectedKey = selected.Key;
        // Selecting alone doesn't open the pane, so the arrow keys can browse; an open pane follows.
        if (ViewModel.HasDetail && selected is TaskRowViewModel row) ViewModel.OpenDetail(row.ItemId);
    }

    /// <summary>The selected row (<see cref="TaskListRow.Key"/>), to select again after the rows are rebuilt.</summary>
    private long? _selectedKey;

    /// <summary>A click on a task, or Enter: opens it in the detail pane. On the completed section's header, expands or collapses it.</summary>
    private async void OnTaskClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TaskRowViewModel row) ViewModel.OpenDetail(row.ItemId);
        else if (e.ClickedItem is CompletedHeaderRow) await ToggleCompletedSectionAsync();
    }

    /// <summary>Date headings are only labels: the arrow keys and clicks pass them by. Containers are reused, so tasks set it back.</summary>
    private static void OnTaskContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args) =>
        args.ItemContainer.IsEnabled = args.Item is not DateHeaderRow;

    /// <summary>
    /// Highlights the detail pane's task again after the rows were rebuilt, or with the pane
    /// closed, the task that was selected.
    /// </summary>
    private void ReselectDetailRow()
    {
        _reselecting = true;
        try
        {
            long? key = ViewModel.Detail?.ItemId ?? _selectedKey;
            TaskList.SelectedItem = ViewModel.Tasks.FirstOrDefault(t => t.Key == key);
        }
        finally
        {
            _reselecting = false;
        }
    }

    /// <summary>Saves what's being typed in the detail pane, before the view changes under it.</summary>
    private async Task CommitFocusedFieldAsync()
    {
        if (await DetailPane.CommitFocusedFieldAsync()) TaskList.Focus(FocusState.Programmatic);
    }

    private void OnDetailTaskOpened(object? sender, EventArgs e) => ReselectDetailRow();

    private async void OnDetailDeleteRequested(object? sender, EventArgs e)
    {
        if (ViewModel.Detail is { IsEditable: true } pane) await ConfirmAndDeleteAsync(pane.ItemId, pane.Title);
    }

    /// <summary>Closes the pane; its task stays selected, for Space, Delete and the arrow keys.</summary>
    private void OnDetailCloseRequested(object? sender, EventArgs e)
    {
        _selectedKey = ViewModel.Detail?.ItemId ?? _selectedKey;
        ViewModel.CloseDetail();
        ReselectDetailRow();
        TaskList.UpdateLayout(); // it may have been hidden behind the pane
        if (TaskList.SelectedItem is { } row && TaskList.ContainerFromItem(row) is Control container) container.Focus(FocusState.Keyboard);
        else TaskList.Focus(FocusState.Keyboard);
    }

    // ---- Task rows ----

    private async void OnCheckBoxClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        if (sender is Control control) control.IsEnabled = false; // no double toggles while it saves
        await ViewModel.ToggleCompletedAsync(row);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Detail)) ArrangeDetail();
        if (e.PropertyName != nameof(MainViewModel.CompletedNotice) || ViewModel.CompletedNotice.Length == 0) return;
        // Read out by screen readers, once it's visible.
        DispatcherQueue.Run(DispatcherQueuePriority.Low, () =>
            FrameworkElementAutomationPeer.CreatePeerForElement(CompletedNoticeText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged));
    }

    /// <summary>Where the edited row was, for focus when the edit takes it out of the view.</summary>
    private int _editedIndex;

    /// <summary>
    /// After an edit the rows are rebuilt; keyboard focus goes back to the edited task's
    /// checkbox, or, if the edit took it out of this view, to the task now in its place, so Tab
    /// and Space carry on from the same spot.
    /// </summary>
    private void OnEdited(object? sender, long itemId)
    {
        ObservableCollection<TaskListRow> tasks = ViewModel.Tasks;
        TaskListRow? row = tasks.OfType<TaskRowViewModel>().FirstOrDefault(t => t.ItemId == itemId)
            ?? tasks.Skip(_editedIndex).FirstOrDefault(t => t is not DateHeaderRow)
            ?? tasks.LastOrDefault(t => t is not DateHeaderRow);
        if (row is null) return;
        // The selected task left the view: the one in its place is selected, ready for the next key.
        if (!ViewModel.HasDetail && _selectedKey == itemId && row.Key != itemId)
        {
            _selectedKey = row.Key;
            ReselectDetailRow();
        }

        // The rebuilt rows get their containers on the next layout pass, so wait for it.
        DispatcherQueue.Run(DispatcherQueuePriority.Low, () =>
        {
            if (TaskList.ContainerFromItem(row) is DependencyObject container && VisualTree.FindCheckBox(container) is { } checkBox)
                checkBox.Focus(FocusState.Keyboard);
        });
    }

    private async void OnRepairClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await ViewModel.RepairEarlyCompletionAsync(row);
    }

    private async void OnEndedOnPurposeClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await ViewModel.ConfirmSeriesEndedAsync(row);
    }

    /// <summary>The task row a button in the list's item template belongs to.</summary>
    private TaskRowViewModel? RowOf(object sender)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskRowViewModel row) return null;
        _editedIndex = Math.Max(0, ViewModel.Tasks.IndexOf(row));
        return row;
    }

    /// <summary>"Edit account" on the bar for an account that can't sign in.</summary>
    private async void OnFixSignInClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: SignInProblem problem } || ViewModel.FindAccount(problem.AccountId) is not { } account) return;
        EditAccountDialog dialog = new(ViewModel.Accounts, account) { XamlRoot = Content.XamlRoot };
        await dialog.ShowAsync();
        if (dialog.SavedName is { } name) ViewModel.OnAccountEdited(name);
    }

    private async Task AddAccountAsync()
    {
        AddAccountDialog dialog = new(ViewModel.Accounts) { XamlRoot = Content.XamlRoot };
        await dialog.ShowAsync();
        if (dialog.Result is { } firstSync) ViewModel.OnAccountAdded(firstSync);
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _searchDelay.Stop();
        _searchDelay.Start();
    }

    private void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        _searchDelay.Stop();
        RunSearch();
    }

    private void RunSearch()
    {
        if (!string.IsNullOrWhiteSpace(SearchBox.Text)) HideSettings(); // searching shows tasks
        bool wasSearching = ViewModel.CurrentView is TaskView.Search;
        ViewModel.SearchAsync(SearchBox.Text).Forget(); // the current view changes at once, its rows when read
        if (ViewModel.CurrentView is { } view && (view is TaskView.Search || wasSearching)) Sidebar.Select(view);
    }

    private void OnSearchEscape(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        SearchBox.Text = "";
        _searchDelay.Stop();
        RunSearch();
    }

    private void OnFindInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        SearchBox.Focus(FocusState.Keyboard);
    }

    private void OnPaneToggleRequested(TitleBar sender, object args) => Sidebar.Toggle();
}
