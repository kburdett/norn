using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Core.Tasks;
using Windows.Foundation;

namespace Norn.App;

/// <summary>A list's menu was asked for, at an entry of the sidebar.</summary>
public sealed record ListMenuRequest(TaskListViewModel List, FrameworkElement Item, FlyoutShowOptions Where);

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

    /// <summary>"+" on an account; its ID.</summary>
    public event EventHandler<long>? NewListRequested;

    /// <summary>A list was right-clicked, or the Menu key pressed on it.</summary>
    public event EventHandler<ListMenuRequest>? ListMenuRequested;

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
        _wide = wide;
        if (!Navigation.IsLoaded) return; // OnNavigationLoaded does it: changed any sooner, NavigationView stays empty
        if (wide == (Navigation.PaneDisplayMode == NavigationViewPaneDisplayMode.Left)) return;
        if (!wide) _openWhenWide = Navigation.IsPaneOpen;
        Navigation.PaneDisplayMode = wide ? NavigationViewPaneDisplayMode.Left : NavigationViewPaneDisplayMode.LeftCompact;
        Navigation.IsPaneOpen = wide && _openWhenWide;
    }

    private bool _wide = true;

    private void OnNavigationLoaded(object sender, RoutedEventArgs e) => Arrange(_wide);

    public void Toggle() => Navigation.IsPaneOpen = !Navigation.IsPaneOpen;

    private void OnPaneOpenedOrClosed(NavigationView sender, object args)
    {
        // The narrow sidebar is 48 px: a fixed 40 px button with just the icon, centered, fits at any
        // display scale (sizing it by padding left no room to spare, and clipped at some scales).
        bool open = Navigation.IsPaneOpen;
        SettingsButton.Padding = open ? new Thickness(12, 8, 12, 8) : new Thickness(0, 8, 0, 8);
        SettingsButton.Width = open ? double.NaN : 40;
        SettingsButton.HorizontalContentAlignment = open ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        SettingsButton.HorizontalAlignment = open ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        SettingsText.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ArrangeEntries();
        if (open && _showCategories && _categoriesEntry is { } entry)
        {
            int first = Navigation.MenuItems.IndexOf(entry) + 2; // past their header
            if (first < Navigation.MenuItems.Count && Navigation.MenuItems[first] is NavigationViewItem category)
                category.Focus(FocusState.Programmatic); // scrolls to it, too
        }
        _showCategories = false;
        Resized?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Set while it opens from the narrow sidebar's Categories entry.</summary>
    private bool _showCategories;

    private void OnNavigationItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (_categoriesEntry is null || !ReferenceEquals(args.InvokedItemContainer, _categoriesEntry)) return;
        _showCategories = true;
        DispatcherQueue.Run(DispatcherQueuePriority.Low, () => Navigation.IsPaneOpen = true); // not yet: NavigationView closes it after a click
    }

    // ---- Entries ----

    /// <summary>What the entries show now, in the same order as the menu's items.</summary>
    private IReadOnlyList<SidebarEntry> _entries = [];

    /// <summary>
    /// The sidebar (design: "UI and UX"): smart lists, then task lists by account, then
    /// categories. Built in code rather than bound, because NavigationView mixes headers and
    /// items. Only what changed since last time is touched, so a sync doesn't make it redraw. The
    /// window then selects the view it shows.
    /// </summary>
    public void Rebuild()
    {
        IReadOnlyList<SidebarEntry> before = _entries;
        IReadOnlyList<SidebarEntry> after = SidebarEntry.All(ViewModel, _settings.HiddenSmartLists);
        if (after.SequenceEqual(before))
        {
            UpdateDots();
            return;
        }

        _building = true;
        try
        {
            IList<object> items = Navigation.MenuItems;
            _entries = []; // if this fails halfway, the next refresh starts again
            if (SidebarEntry.AreSameEntries(before, after))
            {
                for (int i = 0; i < after.Count; i++)
                    if (after[i] is SidebarEntry.View view && !view.Equals(before[i])) Show(view, (NavigationViewItem)items[i]);
            }
            else
            {
                items.Clear();
                foreach (SidebarEntry entry in after) items.Add(NewItem(entry));
            }
            _entries = after;
            UpdateDots();
            ArrangeEntries();
        }
        finally
        {
            _building = false;
        }
    }

    private object NewItem(SidebarEntry entry) => entry switch
    {
        SidebarEntry.Header header => NewHeader(header),
        SidebarEntry.View view => NewViewItem(view),
        SidebarEntry.AllCategories => CategoriesItem(),
    };

    private NavigationViewItem NewViewItem(SidebarEntry.View view)
    {
        NavigationViewItem item = new() { Tag = view.Target, Content = new EntryContent(), Icon = NewIcon(view.Target) };
        Show(view, item);
        if (view.Target is TaskView.List(var id))
        {
            item.ContextRequested += (_, args) =>
            {
                if (ViewModel.Lists.FirstOrDefault(l => l.Id == id) is not { } list) return;
                args.Handled = true;
                FlyoutShowOptions where = new();
                if (args.TryGetPosition(item, out Point at)) where.Position = at; // none from the keyboard: beside the entry
                ListMenuRequested?.Invoke(this, new ListMenuRequest(list, item, where));
            };
        }
        if (view.Target is TaskView.List) item.Loaded += (_, _) => ArrangeDot(item); // it has no template to add the letter to before
        return item;
    }

    /// <summary>
    /// A heading; an account's has "+" to add a list. That's added to its template, which only shows
    /// text, once it has one.
    /// </summary>
    private NavigationViewItemHeader NewHeader(SidebarEntry.Header header)
    {
        NavigationViewItemHeader item = new() { Content = header.Text };
        if (header.AccountId is not { } account) return item;
        item.IsEnabled = true; // NavigationView's headers aren't, and the button wouldn't be either
        item.Loaded += (_, _) => AddNewListButton(item, header.Text, account);
        return item;
    }

    private void AddNewListButton(NavigationViewItemHeader item, string accountName, long accountId)
    {
        if (VisualTree.FindNamed(item, "InnerHeaderGrid") is not Grid grid || grid.Children.OfType<Button>().Any()) return;
        grid.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (VisualTree.FindNamed(item, "HeaderText") is TextBlock text)
        {
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Margin = new Thickness(0, 0, 44, 0); // clear of the button
        }
        Button add = new()
        {
            Style = (Style)Application.Current.Resources["QuietIconButtonStyle"],
            Content = new FontIcon { Glyph = "\uE710", FontSize = 14 }, // Add
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Navigation.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed,
        };
        add.Click += (_, _) => NewListRequested?.Invoke(this, accountId);
        ToolTipService.SetToolTip(add, "New list");
        AutomationProperties.SetName(add, $"New list in {accountName}");
        grid.Children.Add(add);
    }

    private NavigationViewItem CategoriesItem()
    {
        if (_categoriesEntry is null)
        {
            _categoriesEntry = CategoriesEntry();
            _categoriesEntry.Loaded += (_, _) => ShowCategorySelected(); // it has no template to change before
        }
        return _categoriesEntry;
    }

    private static FontIcon NewIcon(TaskView view) => view switch
    {
        TaskView.Smart(var kind) => new FontIcon { Glyph = Glyph(kind) },
        TaskView.List => new FontIcon { Glyph = "", FontSize = 10 }, // CircleFill: a dot in the list's color, as in Tasks.org
        _ => new FontIcon { Glyph = "" },
    };

    /// <summary>Puts what can change (name, count, whether it's read-only) on an entry's item.</summary>
    private static void Show(SidebarEntry.View view, NavigationViewItem item)
    {
        EntryContent content = (EntryContent)item.Content;
        content.Text = view.Name;
        content.IsLocked = view.IsReadOnly;

        // The count: none, a plain number, or (Overdue) a red badge.
        if (view.Count == 0)
        {
            item.InfoBadge = null;
        }
        else
        {
            item.InfoBadge ??= new InfoBadge();
            item.InfoBadge.Value = view.Count;
            item.InfoBadge.Style = (Style)Application.Current.Resources[
                view.Target is TaskView.Smart(SmartList.Overdue) ? "CriticalValueInfoBadgeStyle" : "CountInfoBadgeStyle"];
        }

        string name = OpenTasksName(view.Name, view.Count) + (view.IsReadOnly ? ", read-only" : "");
        ToolTipService.SetToolTip(item, name);
        AutomationProperties.SetName(item, name);
    }

    /// <summary>
    /// Gives each list's dot its color. Checked on every refresh, as a list without its own takes
    /// Windows' accent color, which changes with the theme.
    /// </summary>
    private void UpdateDots()
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i] is not SidebarEntry.View { Target: TaskView.List } list) continue;
            NavigationViewItem item = (NavigationViewItem)Navigation.MenuItems[i];
            Brush wanted = Bind.ListDot(list.Color);
            if (item.Icon.Foreground is SolidColorBrush shown && wanted is SolidColorBrush { Color: var color } && shown.Color == color) continue;
            item.Icon.Foreground = wanted;
            ArrangeDot(item); // its letter's color goes with it
        }
    }

    /// <summary>
    /// The narrow sidebar's one entry for every category: they'd all have the same icon there, with
    /// their names only in tooltips, which touch doesn't have. Opens the sidebar.
    /// </summary>
    private NavigationViewItem? _categoriesEntry;

    private static NavigationViewItem CategoriesEntry()
    {
        NavigationViewItem item = new()
        {
            Content = new EntryContent { Text = "Categories" },
            Icon = new FontIcon { Glyph = "\uE8EC" }, // Tag
            Tag = "categories",
            SelectsOnInvoked = false, // it only opens the sidebar
        };
        ToolTipService.SetToolTip(item, "Categories");
        AutomationProperties.SetName(item, "Categories (opens the sidebar)");
        return item;
    }

    /// <summary>
    /// Fits the entries to the sidebar. In the narrow one, categories become a single entry, and a
    /// list's dot has its first letter. A count there would sit on top of its icon, so only
    /// Overdue's shows, moved clear of the scroll bar; the others are in the tooltips.
    /// </summary>
    private void ArrangeEntries()
    {
        bool open = Navigation.IsPaneOpen;
        bool categories = false;
        foreach (FrameworkElement entry in Navigation.MenuItems.OfType<FrameworkElement>())
        {
            if (ReferenceEquals(entry, _categoriesEntry))
            {
                entry.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
                categories = true;
                continue;
            }
            if (categories) entry.Visibility = open ? Visibility.Visible : Visibility.Collapsed; // they come last
            if (entry is NavigationViewItemHeader && VisualTree.FindNamed(entry, "InnerHeaderGrid") is Grid header)
            {
                foreach (Button add in header.Children.OfType<Button>()) add.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            }
            if (entry is not NavigationViewItem item) continue;
            if (item.Tag is TaskView.List) ArrangeDot(item);
            if (item.InfoBadge is not { } badge) continue;
            bool overdue = item.Tag is TaskView.Smart { Kind: SmartList.Overdue };
            badge.Visibility = open || overdue ? Visibility.Visible : Visibility.Collapsed;
            badge.Margin = new Thickness(0, 0, open ? 0 : 10, 0);
        }
    }

    /// <summary>
    /// A list's dot: in the narrow sidebar, larger and with the name's first letter on it. The letter
    /// is added to the entry's template, as an icon can only be one glyph.
    /// </summary>
    private void ArrangeDot(NavigationViewItem item)
    {
        const string LetterName = "DotLetter";
        if (VisualTree.FindNamed(item, "IconBox") is not { } dot || VisualTree.FindNamed(item, "ContentGrid") is not Grid grid) return; // not shown yet
        bool open = Navigation.IsPaneOpen;
        dot.Height = open ? 16 : 22; // 16 is NavigationView's own
        TextBlock? letter = grid.Children.OfType<TextBlock>().FirstOrDefault(t => t.Name == LetterName);
        if (letter is null)
        {
            if (open) return;
            letter = new TextBlock
            {
                Name = LetterName,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            AutomationProperties.SetAccessibilityView(letter, AccessibilityView.Raw); // the entry has the whole name
            grid.Children.Add(letter);
        }
        letter.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        if (item.Content is EntryContent entry) letter.Text = Phrases.Initial(entry.Text);
        if (item.Icon is FontIcon { Foreground: SolidColorBrush { Color: var c } })
        {
            Rgba text = ListColor.TextOn(new Rgba(c.R, c.G, c.B, c.A));
            letter.Foreground = new SolidColorBrush(ColorHelper.FromArgb(text.A, text.R, text.G, text.B));
        }
    }

    /// <summary>The accessible name of a sidebar item: "Today, 1 open task".</summary>
    private static string OpenTasksName(string name, int count) =>
        string.Create(CultureInfo.CurrentCulture, $"{name}, {count} open task{(count == 1 ? "" : "s")}");

    private static string Glyph(SmartList kind) => kind switch
    {
        SmartList.Today => "",    // CalendarDay
        SmartList.Focus => "",    // FavoriteStar
        SmartList.Upcoming => "", // Calendar
        SmartList.Overdue => "",  // Warning
        SmartList.Started => "",  // Play
        SmartList.All => "",      // BulletedList
        _ => "",
    };

    // ---- Selection ----

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_building || args.SelectedItem is not NavigationViewItem { Tag: TaskView view }) return;
        _selected = view;
        ShowCategorySelected();
        ViewChosen?.Invoke(this, view);
    }

    private TaskView? _selected;

    /// <summary>
    /// With a category shown, the narrow sidebar's Categories entry looks selected: the category's own
    /// is hidden there. Only the look, as NavigationView closes the sidebar when its selection moves.
    /// </summary>
    private void ShowCategorySelected()
    {
        if (_categoriesEntry is not { } entry) return;
        bool selected = _selected is TaskView.Category;
        if (VisualTree.FindNamed(entry, "SelectionIndicator") is { } bar) bar.Opacity = selected ? 1 : 0;
        entry.Background = selected ? (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"] : new SolidColorBrush(Colors.Transparent);
        AutomationProperties.SetName(entry,
            _selected is TaskView.Category(var name) ? $"Categories, {name} selected (opens the sidebar)"
            : "Categories (opens the sidebar)");
    }

    /// <summary>Selects the entry for <paramref name="view"/>, if it has one, without showing it again; null selects none.</summary>
    public void Select(TaskView? view)
    {
        _selected = view;
        ShowCategorySelected();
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
