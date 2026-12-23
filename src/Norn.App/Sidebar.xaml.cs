using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Core.Tasks;

namespace Norn.App;

/// <summary>The sidebar, with the rest of the window (<see cref="Body"/>) beside it.</summary>
public sealed partial class Sidebar : UserControl
{
    /// <summary>Set by <see cref="Attach"/>.</summary>
    private AppSettings _settings = null!;

    /// <summary>Set while the selection or entries change in code (not the user picking one).</summary>
    private bool _building;

    public Sidebar() => InitializeComponent();

    /// <summary>Set by <see cref="Attach"/>, before the sidebar is ever shown.</summary>
    public MainViewModel ViewModel { get; private set; } = null!;

    /// <summary>What's beside the sidebar.</summary>
    public UIElement? Body
    {
        get => Navigation.Content as UIElement;
        set => Navigation.Content = value;
    }

    /// <summary>The user picked a list, a smart list or a category.</summary>
    public event EventHandler<TaskView>? ViewChosen;

    public event EventHandler? SettingsChosen;

    /// <summary>It was opened or closed (to just its icons).</summary>
    public event EventHandler? Resized;

    public void Attach(MainViewModel viewModel, AppSettings settings)
    {
        ViewModel = viewModel;
        _settings = settings;
    }

    /// <summary>The views it offers, from the top.</summary>
    public IReadOnlyList<TaskView> Views =>
        Navigation.MenuItems.OfType<NavigationViewItem>().Select(i => i.Tag).OfType<TaskView>().ToList();

    // ---- Size ----

    /// <summary>The width it takes from what's beside it; opened over that, it takes no more than its icons do.</summary>
    public double TakenWidth => Navigation is { PaneDisplayMode: NavigationViewPaneDisplayMode.Left, IsPaneOpen: true }
        ? Navigation.OpenPaneLength
        : Navigation.CompactPaneLength;

    /// <summary>Whether it was open when the window was last wide enough for it: the user may have closed it.</summary>
    private bool _openWhenWide = true;

    /// <summary>In a wide window it's open beside the task list; in a narrow one it's icons only, and opens over the list.</summary>
    public void Arrange(bool wide)
    {
        if (wide == (Navigation.PaneDisplayMode == NavigationViewPaneDisplayMode.Left)) return;
        if (!wide) _openWhenWide = Navigation.IsPaneOpen;
        Navigation.PaneDisplayMode = wide ? NavigationViewPaneDisplayMode.Left : NavigationViewPaneDisplayMode.LeftCompact;
        Navigation.IsPaneOpen = wide && _openWhenWide;
    }

    public void Toggle() => Navigation.IsPaneOpen = !Navigation.IsPaneOpen;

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
        Resized?.Invoke(this, EventArgs.Empty);
    }

    // ---- Entries ----

    /// <summary>
    /// The sidebar (design: "smart lists, then the CalDAV task lists grouped by account, then
    /// categories"). Built in code rather than bound, because NavigationView mixes headers and
    /// items. The window then selects the view it shows.
    /// </summary>
    public void Rebuild()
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
            Icon = new FontIcon { Glyph = "", FontSize = 10, Foreground = Bind.ListDot(list.Color) }, // CircleFill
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

    // ---- Selection ----

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!_building && args.SelectedItem is NavigationViewItem { Tag: TaskView view }) ViewChosen?.Invoke(this, view);
    }

    /// <summary>Selects the entry for <paramref name="view"/>, if it has one, without showing it again; null selects none.</summary>
    public void Select(TaskView? view)
    {
        _building = true;
        try
        {
            Navigation.SelectedItem = view is null ? null : Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => Equals(i.Tag, view));
        }
        finally
        {
            _building = false;
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => SettingsChosen?.Invoke(this, EventArgs.Empty);

    /// <summary>The accent bar hidden while Settings is open.</summary>
    private FrameworkElement? _hiddenIndicator;

    /// <summary>Settings is the selection now, in place of any entry.</summary>
    public void SelectSettings()
    {
        // NavigationView can leave the old entry's accent bar showing after its selection is
        // cleared, so it's hidden here until the page closes.
        if (Navigation.SelectedItem is NavigationViewItem selected && VisualTree.FindNamed(selected, "SelectionIndicator") is { } bar)
        {
            bar.Visibility = Visibility.Collapsed;
            _hiddenIndicator = bar;
        }
        Select(null);
        ShowSettingsSelected(true);
    }

    /// <summary>The settings page closed.</summary>
    public void DeselectSettings()
    {
        ShowSettingsSelected(false);
        if (_hiddenIndicator is { } bar) bar.Visibility = Visibility.Visible;
        _hiddenIndicator = null;
    }

    /// <summary>The Settings button's selected look, like a sidebar item's: a highlight and the accent bar.</summary>
    private void ShowSettingsSelected(bool selected)
    {
        SettingsIndicator.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        SettingsButton.Background = selected
            ? (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"]
            : new SolidColorBrush(Colors.Transparent);
    }
}
