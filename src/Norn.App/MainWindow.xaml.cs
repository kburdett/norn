using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Norn.Agent;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Core.Tasks;
using Windows.Graphics;
using Windows.UI.Text;
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace Norn.App;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherQueueTimer _searchDelay;
    private bool _building;

    public MainWindow(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(AppPaths.Icon); // the taskbar's and Alt+Tab's

        // Search as you type, a moment after the typing stops.
        _searchDelay = DispatcherQueue.CreateTimer();
        _searchDelay.Interval = TimeSpan.FromMilliseconds(250);
        _searchDelay.IsRepeating = false;
        _searchDelay.OnTick(RunSearch);

        ViewModel.ListsChanged += (_, _) => BuildSidebar();
        ViewModel.Edited += OnEdited;
        ViewModel.RowsReplaced += (_, _) => ReselectDetailRow();
        TaskList.ContainerContentChanging += OnTaskContainerChanging;
        TitleContent.Loaded += (_, _) => AlignSearchBox();
        TitleContent.SizeChanged += (_, _) => AlignSearchBox(); // the title comes and goes with the window's width
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        if (Content is UIElement root) AddNumberShortcuts(root);

        _settings = AppSettings.Current;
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

    /// <summary>
    /// The sidebar (design: "smart lists, then the CalDAV task lists grouped by account, then
    /// categories"). Built in code rather than bound, because NavigationView mixes headers and
    /// items. Keeps the current view selected across reloads.
    /// </summary>
    private void BuildSidebar()
    {
        List<object> items = new();
        if (ViewModel.HasAccounts)
        {
            foreach ((SmartList kind, int count) in ViewModel.SmartListCounts.Where(l => !_settings.HiddenSmartLists.Contains(l.Kind)))
                items.Add(Item(new TaskView.Smart(kind), kind.ToString(), Glyph(kind), count,
                    critical: kind == SmartList.Overdue && count > 0));
        }

        string? account = null;
        foreach (TaskListViewModel list in ViewModel.Lists)
        {
            if (list.AccountName != account)
            {
                account = list.AccountName;
                items.Add(new NavigationViewItemHeader { Content = account });
            }
            items.Add(ListItem(list));
        }

        if (ViewModel.Categories.Count > 0)
        {
            items.Add(new NavigationViewItemHeader { Content = "Categories" });
            foreach ((string name, int count) in ViewModel.Categories)
                items.Add(Item(new TaskView.Category(name), name, "", count, critical: false));
        }

        _building = true;
        try
        {
            // The same entries as before (the usual case after a sync): update them in place, so
            // the sidebar doesn't redraw. Lists or categories came or went: rebuild it.
            if (!UpdateSidebarInPlace(items))
            {
                Navigation.MenuItems.Clear();
                foreach (object item in items) Navigation.MenuItems.Add(item);
            }
            ArrangeCounts();
        }
        finally
        {
            _building = false;
        }

        // On the settings page, stay there: the rebuilt sidebar just reselects Settings.
        if (ViewModel.IsSettingsOpen)
        {
            _building = true;
            Navigation.SelectedItem = null;
            _building = false;
            return;
        }

        // Show the same view as before the reload; on first load, the sidebar's first: Today, unless it's hidden.
        TaskView? view = ViewModel.CurrentView
            ?? (ViewModel.HasAccounts && ViewModel.Lists.Count > 0
                ? Navigation.MenuItems.OfType<NavigationViewItem>().Select(i => i.Tag).OfType<TaskView>().FirstOrDefault()
                : null);
        if (view is not null) DisplayAsync(view).Forget();
    }

    /// <summary>What identifies a sidebar entry across rebuilds: its view, or a header's text.</summary>
    private static object? SidebarKey(object item) => item switch
    {
        NavigationViewItem { Tag: TaskView view } => view,
        NavigationViewItemHeader header => "header:" + header.Content,
        _ => null,
    };

    /// <summary>
    /// Copies what can change (name, count, badge style, tooltip, accessible name, a list's color)
    /// from freshly built entries onto the shown ones, if both have the same entries in the same
    /// order; false otherwise. Each property is set only when it differs, so nothing redraws needlessly.
    /// </summary>
    private bool UpdateSidebarInPlace(List<object> items)
    {
        IList<object> shown = Navigation.MenuItems;
        if (shown.Count != items.Count) return false;
        for (int i = 0; i < items.Count; i++)
            if (!Equals(SidebarKey(shown[i]), SidebarKey(items[i]))) return false;

        for (int i = 0; i < items.Count; i++)
        {
            if (shown[i] is not NavigationViewItem old || items[i] is not NavigationViewItem fresh) continue;
            if (old.Content is EntryContent oldEntry && fresh.Content is EntryContent newEntry)
            {
                if (oldEntry.Text != newEntry.Text) oldEntry.Text = newEntry.Text;
                if (oldEntry.IsLocked != newEntry.IsLocked) oldEntry.IsLocked = newEntry.IsLocked;
            }
            string name = AutomationProperties.GetName(fresh);
            if (AutomationProperties.GetName(old) != name)
                AutomationProperties.SetName(old, name);
            object tip = ToolTipService.GetToolTip(fresh);
            if (!Equals(ToolTipService.GetToolTip(old), tip)) ToolTipService.SetToolTip(old, tip);

            // The count badge: none, a plain one, or (Overdue) a critical one.
            switch (old.InfoBadge, fresh.InfoBadge)
            {
                case (null, null):
                    break;
                case ({ } badge, { } wanted):
                    if (badge.Value != wanted.Value) badge.Value = wanted.Value;
                    if (badge.Style != wanted.Style) badge.Style = wanted.Style;
                    break;
                default:
                    old.InfoBadge = fresh.InfoBadge;
                    break;
            }

            // A list's dot takes the list's color, which another app can change.
            if (old.Icon is FontIcon { Foreground: SolidColorBrush oldColor } dot
                && fresh.Icon is FontIcon { Foreground: SolidColorBrush newColor } && oldColor.Color != newColor.Color)
                dot.Foreground = newColor;
        }
        return true;
    }

    private static NavigationViewItem Item(TaskView view, string name, string glyph, int count, bool critical)
    {
        NavigationViewItem item = new() { Content = new EntryContent { Text = name }, Tag = view, Icon = new FontIcon { Glyph = glyph } };
        if (count > 0)
        {
            item.InfoBadge = CountBadge(count, critical);
        }
        ToolTipService.SetToolTip(item, OpenTasksName(name, count));
        AutomationProperties.SetName(item, OpenTasksName(name, count));
        return item;
    }

    /// <summary>A plain number, or (Overdue) a red badge.</summary>
    private static InfoBadge CountBadge(int count, bool critical) => new()
    {
        Value = count,
        Style = (Style)Application.Current.Resources[critical ? "CriticalValueInfoBadgeStyle" : "CountInfoBadgeStyle"],
    };

    /// <summary>
    /// In the narrow sidebar a count sits on top of its icon, so only Overdue's shows, moved clear
    /// of the scroll bar. The others are in the tooltips.
    /// </summary>
    private void ArrangeCounts()
    {
        bool open = Navigation.IsPaneOpen;
        foreach (NavigationViewItem item in Navigation.MenuItems.OfType<NavigationViewItem>())
        {
            if (item.InfoBadge is not { } badge) continue;
            bool overdue = item.Tag is TaskView.Smart { Kind: SmartList.Overdue };
            badge.Visibility = open || overdue ? Visibility.Visible : Visibility.Collapsed;
            badge.Margin = new Thickness(0, 0, open ? 0 : 10, 0);
        }
    }

    private static NavigationViewItem ListItem(TaskListViewModel list)
    {
        // The list's color as a dot for its icon, as in Tasks.org (all that shows when the sidebar is narrow).
        NavigationViewItem item = new()
        {
            Tag = new TaskView.List(list.Id),
            Content = new EntryContent { Text = list.Name, IsLocked = list.IsReadOnly },
            Icon = new FontIcon { Glyph = "", FontSize = 10, Foreground = list.ColorBrush }, // CircleFill
        };
        if (list.OpenTasks > 0) item.InfoBadge = CountBadge(list.OpenTasks, critical: false);
        string name = OpenTasksName(list.Name, list.OpenTasks) + (list.IsReadOnly ? ", read-only" : "");
        ToolTipService.SetToolTip(item, name);
        AutomationProperties.SetName(item, name);
        return item;
    }

    /// <summary>The accessible name of a sidebar item: "Today, 1 open task".</summary>
    private static string OpenTasksName(string name, int count) =>
        string.Create(CultureInfo.CurrentCulture, $"{name}, {count} open task{(count == 1 ? "" : "s")}");

    private static string Glyph(SmartList kind) => kind switch
    {
        SmartList.Today => "",    // CalendarDay
        SmartList.Upcoming => "", // Calendar
        SmartList.Overdue => "",  // Warning
        SmartList.Started => "",  // Play
        SmartList.All => "",      // BulletedList
        _ => "",
    };

    /// <summary>Shows <paramref name="view"/> and selects its sidebar item (none for a search).</summary>
    /// <returns>Whether it's what's shown in the end (see <see cref="MainViewModel.ShowAsync"/>).</returns>
    private Task<bool> DisplayAsync(TaskView view)
    {
        HideSettings();
        SelectFor(view);
        return ViewModel.ShowAsync(view); // also refreshes when the selection didn't change
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_building) return;
        if (args.SelectedItem is not NavigationViewItem { Tag: TaskView view }) return;
        HideSettings();
        SearchBox.Text = ""; // picking a list leaves the search
        ViewModel.ShowAsync(view).Forget();
    }

    /// <summary>Puts the settings page in the task view's place.</summary>
    private void ShowSettings()
    {
        if (ViewModel.IsSettingsOpen) return;
        ViewModel.OpenSettings();
        SettingsHost.Content = new SettingsPage(ViewModel.Settings!, ViewModel);
        SettingsHost.Visibility = Visibility.Visible;
        TaskViewGrid.Visibility = Visibility.Collapsed;
        // NavigationView can leave the old entry's accent bar showing after its selection is
        // cleared, so it's hidden here until the page closes.
        if (Navigation.SelectedItem is NavigationViewItem selected && FindNamed(selected, "SelectionIndicator") is { } bar)
        {
            bar.Visibility = Visibility.Collapsed;
            _hiddenIndicator = bar;
        }
        _building = true;
        Navigation.SelectedItem = null; // Settings is the selection now
        _building = false;
        ShowSettingsSelected(true);
    }

    /// <summary>The accent bar hidden while Settings is open.</summary>
    private FrameworkElement? _hiddenIndicator;

    private static FrameworkElement? FindNamed(DependencyObject parent, string name)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement element && element.Name == name) return element;
            if (FindNamed(child, name) is { } found) return found;
        }
        return null;
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => ShowSettings();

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
        foreach (string line in request.Tasks) tasks.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap });
        StackPanel content = new() { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = request.Message, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new ScrollViewer { Content = tasks, MaxHeight = 280 });
        ContentDialog dialog = new()
        {
            XamlRoot = Content.XamlRoot,
            Title = request.Title,
            Content = content,
            PrimaryButtonText = request.Action,
            CloseButtonText = "Don't allow",
            DefaultButton = ContentDialogButton.Close,
        };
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

    /// <summary>The Settings button's selected look, like a sidebar item's: a highlight and the accent bar.</summary>
    private void ShowSettingsSelected(bool selected)
    {
        SettingsIndicator.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        SettingsButton.Background = selected
            ? (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"]
            : new SolidColorBrush(Colors.Transparent);
    }

    /// <summary>Back to the task view (choosing a list, a shortcut, or a search).</summary>
    private void HideSettings()
    {
        if (!ViewModel.IsSettingsOpen) return;
        ViewModel.CloseSettings();
        SettingsHost.Content = null;
        SettingsHost.Visibility = Visibility.Collapsed;
        ArrangeDetail(); // shows the task view again
        ShowSettingsSelected(false);
        if (_hiddenIndicator is { } bar) bar.Visibility = Visibility.Visible;
        _hiddenIndicator = null;
        // Settings such as the map provider change how the pane shows its task: rebuild it.
        if (ViewModel.Detail is { } detail) ViewModel.OpenDetail(detail.ItemId);
    }

    private async void OnAddAccountClick(object sender, RoutedEventArgs e) => await AddAccountAsync();

    // ---- Title bar and sidebar ----

    private void OnTitleBarSizeChanged(object sender, SizeChangedEventArgs e) => AlignSearchBox();

    private void OnPaneOpenedOrClosed(NavigationView sender, object args)
    {
        // Narrow sidebar: just the two icons, one above the other.
        bool open = Navigation.IsPaneOpen;
        Grid.SetColumn(SyncButton, open ? 1 : 0); // right-justified beside Settings, or below it
        Grid.SetRow(SyncButton, open ? 0 : 1);
        SyncButton.HorizontalAlignment = open ? HorizontalAlignment.Right : HorizontalAlignment.Left;

        // The narrow sidebar is 48 px: fixed 40 px buttons with the icon centered fit at any display
        // scale (sizing them by padding left no room to spare, and clipped at some scales).
        PaneFooterPanel.Margin = new Thickness(4, 4, 4, 8);
        foreach (Button button in new[] { SettingsButton, SyncButton })
        {
            button.Padding = open ? new Thickness(12, 8, 12, 8) : new Thickness(0, 8, 0, 8);
            button.Width = open ? double.NaN : 40;
            button.HorizontalContentAlignment = open && ReferenceEquals(button, SettingsButton) ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        }
        SettingsButton.HorizontalAlignment = open ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        SettingsText.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ArrangeCounts();
        AlignSearchBox();
        ArrangeDetail(); // more or less room for it
    }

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

    // ---- Status bar ----

    private void OnSyncStatusClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.HasSyncError) FlyoutBase.ShowAttachedFlyout(SyncStatusButton);
        else ViewModel.SyncCommand.Execute(null);
    }

    // ---- Delete, move and keyboard ----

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

    private async void OnDeleteTaskClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is { IsEditable: true } pane) await ConfirmAndDeleteAsync(pane.ItemId, pane.Title);
    }

    /// <summary>Asks first: a delete reaches the server, and takes subtasks along.</summary>
    private async Task ConfirmAndDeleteAsync(long itemId, string title)
    {
        int subtasks = ViewModel.CountSubtasks(itemId);
        ContentDialog dialog = new()
        {
            XamlRoot = Content.XamlRoot,
            Title = "Delete this task?",
            Content = $"“{title}” will be deleted here and on the server"
                + (subtasks == 0 ? "." : subtasks == 1 ? ", with its subtask." : $", with its {subtasks} subtasks."),
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) await ViewModel.DeleteTaskAsync(itemId, title);
    }

    /// <summary>
    /// The list's keys (design: "Keyboard"): Space completes or unchecks the selected task, Delete
    /// deletes it (after asking), and Enter opens it, then goes to its title in the detail pane.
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
            case VirtualKey.Space when row.CanToggle:
                e.Handled = true;
                _editedIndex = Math.Max(0, ViewModel.Tasks.IndexOf(row));
                await ViewModel.ToggleCompletedAsync(row);
                break;
            case VirtualKey.Delete when row.CanToggle:
                e.Handled = true;
                await ConfirmAndDeleteAsync(row.ItemId, row.Title);
                break;
            case VirtualKey.Enter when ViewModel.Detail?.ItemId == row.ItemId: // otherwise Enter opens it (OnTaskClick)
                e.Handled = true;
                DetailTitle.Focus(FocusState.Keyboard);
                break;
        }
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
        ContentDialog dialog = new()
        {
            XamlRoot = Content.XamlRoot,
            Title = "Delete completed tasks?",
            Content = Phrases.Count(header.Deletable, "completed task")
                + $" in “{ViewModel.Heading}” will be deleted here and on the server. Open tasks aren't touched.",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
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
                List<NavigationViewItem> items = Navigation.MenuItems.OfType<NavigationViewItem>().Where(i => i.Tag is TaskView).ToList();
                if (index >= items.Count) return;
                args.Handled = true;
                await CommitFocusedFieldAsync();
                SearchBox.Text = "";
                await DisplayAsync((TaskView)items[index].Tag);
            };
            root.KeyboardAccelerators.Add(accelerator);
        }
    }

    private async void OnUseMineClick(object sender, RoutedEventArgs e) => await ViewModel.ApplyConflictCopyAsync();

    private async void OnKeepServersClick(object sender, RoutedEventArgs e) => await ViewModel.DiscardConflictCopyAsync();

    private async void OnResolveKeepMineClick(object sender, RoutedEventArgs e) => await ViewModel.ResolveConflictAsync(keepMine: true);

    private async void OnResolveUseServerClick(object sender, RoutedEventArgs e) => await ViewModel.ResolveConflictAsync(keepMine: false);

    // ---- Undo ----

    private async void OnUndoClick(object sender, RoutedEventArgs e) => await ViewModel.UndoAsync();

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

    private void OnNotificationsOpened(object sender, object e) => ViewModel.MarkNotificationsRead();

    private async void OnAgentActivityOpened(object sender, object e) => await ViewModel.OpenAgentActivityAsync();

    private void OnAgentActivityClosed(object sender, object e) => ViewModel.CloseAgentActivity();

    private async void OnAgentUndoClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: AgentActivityRowViewModel row }) await ViewModel.UndoAgentActivityAsync(row);
    }

    private void OnClearNotificationsClick(object sender, RoutedEventArgs e) => ViewModel.ClearNotifications();

    private void OnSyncRetryClick(object sender, RoutedEventArgs e) => FlyoutBase.GetAttachedFlyout(SyncStatusButton)?.Hide();

    // ---- Quick add ----

    private void OnNewTaskInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!ViewModel.CanQuickAdd) return;
        args.Handled = true;
        ShowQuickAdd();
    }

    private void OnQuickAddOpened(object sender, object e) => QuickAddBox.Focus(FocusState.Programmatic);

    private void OnQuickAddClick(object sender, RoutedEventArgs e) => ShowQuickAdd();

    /// <summary>
    /// Opens quick add across the window, just under the title bar: placed against the window,
    /// not the button, so it can use the full width.
    /// </summary>
    private void ShowQuickAdd()
    {
        if (Content is not FrameworkElement root) return;
        QuickAddFlyout.ShowAt(root, new FlyoutShowOptions
        {
            Position = new Windows.Foundation.Point(16, AppTitleBar.ActualHeight),
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
        });
    }

    /// <summary>The window's width less a 16 px margin each side and the flyout's own padding and border (~34 px).</summary>
    private void OnQuickAddOpening(object sender, object e)
    {
        if (Content is FrameworkElement root) QuickAddPanel.Width = Math.Max(320, root.ActualWidth - 32 - 34);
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
        ("Repeat", ["daily", "every 3 days", "every mon, wed", "every weekday"], "every! repeats from when it's done"),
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

    /// <summary>A click on a task, or Enter: opens it in the detail pane.</summary>
    private void OnTaskClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TaskRowViewModel row) ViewModel.OpenDetail(row.ItemId);
    }

    /// <summary>Date headings are only labels: the arrow keys and clicks pass them by. Containers are reused, so tasks set it back.</summary>
    private static void OnTaskContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args) =>
        args.ItemContainer.IsEnabled = args.Item is not DateHeaderRow;

    // ---- The pane's parent and subtasks ----

    private void OnPaneParentClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.PaneParent is { } parent) OpenFromPane(parent.ItemId);
    }

    private void OnSubtaskClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) OpenFromPane(row.ItemId);
    }

    private void OpenFromPane(long itemId)
    {
        ViewModel.OpenDetail(itemId);
        ReselectDetailRow();
        DetailTitle.Focus(FocusState.Programmatic); // the link that had it is gone
    }

    private async void OnSubtaskCheckClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        if (sender is Control control) control.IsEnabled = false; // no double toggles while it saves
        await ViewModel.ToggleCompletedAsync(row, fromList: false);
        // Its row was replaced by one that looks different: put the focus back on the checkbox.
        DispatcherQueue.Run(DispatcherQueuePriority.Low, () =>
        {
            SubtaskList.UpdateLayout(); // the new row has no checkbox until it's laid out
            int index = ViewModel.PaneSubtasks.ToList().FindIndex(t => t.ItemId == row.ItemId);
            if (index >= 0 && SubtaskList.ContainerFromIndex(index) is { } container && FindCheckBox(container) is { } box) box.Focus(FocusState.Programmatic);
        });
    }

    private async void OnSubtaskBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await ViewModel.AddSubtaskAsync(); // focus stays in the box, ready for the next one
    }

    private async void OnAddSubtaskClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.AddSubtaskAsync();
        SubtaskBox.Focus(FocusState.Programmatic);
    }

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

    /// <summary>Closes the pane; its task stays selected, for Space, Delete and the arrow keys.</summary>
    private void CloseDetail()
    {
        _selectedKey = ViewModel.Detail?.ItemId ?? _selectedKey;
        ViewModel.CloseDetail();
        ReselectDetailRow();
        TaskList.UpdateLayout(); // it may have been hidden behind the pane
        if (TaskList.SelectedItem is { } row && TaskList.ContainerFromItem(row) is Control container) container.Focus(FocusState.Keyboard);
        else TaskList.Focus(FocusState.Keyboard);
    }

    /// <summary>
    /// Saves what's being typed in the pane. For switching views without moving focus (a shortcut,
    /// a reminder): that can close the pane, and its boxes otherwise save only when focus leaves them.
    /// </summary>
    private async Task CommitFocusedFieldAsync()
    {
        if (ViewModel.Detail is not { IsEditable: true } detail || Content?.XamlRoot is not { } root) return;
        object? focused = FocusManager.GetFocusedElement(root);
        if (ReferenceEquals(focused, DetailTitle)) await detail.CommitTitleAsync(DetailTitle.Text);
        else if (ReferenceEquals(focused, NotesBox)) await detail.CommitDescriptionAsync(NotesBox.Text, keepEditing: false);
        else return;
        TaskList.Focus(FocusState.Programmatic);
    }

    private void OnDetailCloseClick(object sender, RoutedEventArgs e) => CloseDetail();

    private void OnDetailEscape(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        CloseDetail();
    }

    private async void OnDetailTitleLostFocus(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is { } detail && sender is TextBox box) await detail.CommitTitleAsync(box.Text);
    }

    private async void OnDetailTitleKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || ViewModel.Detail is not { } detail || sender is not TextBox box) return;
        e.Handled = true;
        await detail.CommitTitleAsync(box.Text);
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
            ReminderRows.Children.Add(new TextBlock { Text = "No reminders yet.", Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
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
                Padding = new Thickness(6),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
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
            HyperlinkButton add = new() { Content = detail.DescribeReminder(preset), Padding = new Thickness(0, 2, 0, 2) };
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
        if (e.PropertyName == nameof(MainViewModel.CompletedNotice) && ViewModel.CompletedNotice.Length > 0)
        {
            // Read out by screen readers, once it's visible.
            DispatcherQueue.Run(DispatcherQueuePriority.Low, () =>
                FrameworkElementAutomationPeer.CreatePeerForElement(CompletedNoticeText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged));
        }
        if (e.PropertyName != nameof(MainViewModel.Detail)) return;
        ArrangeDetail();
        if (_notesSource is not null) _notesSource.PropertyChanged -= OnDetailPropertyChanged;
        _notesSource = ViewModel.Detail;
        if (_notesSource is not null) _notesSource.PropertyChanged += OnDetailPropertyChanged;
        RenderNotes();
    }

    private void OnDetailPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskDetailViewModel.NoteBlocks)) RenderNotes();
    }

    private void StartEditingNotes()
    {
        if (ViewModel.Detail is not { IsEditable: true } detail) return;
        detail.IsEditingNotes = true;
        DispatcherQueue.Run(DispatcherQueuePriority.Low, () => NotesBox.Focus(FocusState.Programmatic));
    }

    private void OnEditNotesClick(object sender, RoutedEventArgs e) => StartEditingNotes();

    private void OnNotesDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => StartEditingNotes();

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
                Run run = new() { Text = inline.Text };
                if (inline.Style.HasFlag(NoteStyle.Bold)) run.FontWeight = FontWeights.SemiBold;
                if (inline.Style.HasFlag(NoteStyle.Italic)) run.FontStyle = FontStyle.Italic;
                if (inline.Style.HasFlag(NoteStyle.Strikethrough)) run.TextDecorations = TextDecorations.Strikethrough;
                if (inline.Style.HasFlag(NoteStyle.Code)) run.FontFamily = mono;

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

        // Switching to another window also raises LostFocus, though the box keeps focus within
        // Norn: save, but stay in the box so editing carries on on return.
        bool stillFocused = ReferenceEquals(FocusManager.GetFocusedElement(box.XamlRoot), box);
        await detail.CommitDescriptionAsync(box.Text, keepEditing: stillFocused);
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
        (CalendarView calendar, DateTimeOffset? date) = ReferenceEquals(sender, StartFlyout) ? (StartCalendar, detail.StartDate) : (DueCalendar, detail.DueDate);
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

    private async void OnClearDueClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is { } detail) await detail.ClearDueAsync();
    }

    private async void OnClearStartClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is { } detail) await detail.ClearStartAsync();
    }

    private async void OnClearDueTimeClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is { } detail) await detail.PickDueTimeAsync(null);
    }

    private async void OnClearStartTimeClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Detail is { } detail) await detail.PickStartTimeAsync(null);
    }

    // ---- Task rows ----

    private async void OnCheckBoxClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        if (sender is Control control) control.IsEnabled = false; // no double toggles while it saves
        await ViewModel.ToggleCompletedAsync(row);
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
            if (TaskList.ContainerFromItem(row) is DependencyObject container && FindCheckBox(container) is { } checkBox)
                checkBox.Focus(FocusState.Keyboard);
        });
    }

    private static CheckBox? FindCheckBox(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if ((child as CheckBox ?? FindCheckBox(child)) is { } found) return found;
        }
        return null;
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
        if (ViewModel.CurrentView is { } view && (view is TaskView.Search || wasSearching)) SelectFor(view);
    }

    /// <summary>Selects the sidebar item for <paramref name="view"/>, without showing it again.</summary>
    private void SelectFor(TaskView view)
    {
        _building = true;
        try
        {
            Navigation.SelectedItem = Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => Equals(i.Tag, view));
        }
        finally
        {
            _building = false;
        }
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

    private void OnPaneToggleRequested(TitleBar sender, object args) => Navigation.IsPaneOpen = !Navigation.IsPaneOpen;
}
