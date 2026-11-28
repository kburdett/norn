using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Norn.App.ViewModels;
using Windows.Graphics;

namespace Norn.App;

public sealed partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.Resize(new SizeInt32(1200, 780));

        ViewModel.Load();
        BuildSidebar();
    }

    public MainViewModel ViewModel { get; }

    /// <summary>
    /// The sidebar: a header per account, then its lists with their color and open count. Built
    /// in code rather than bound, because NavigationView mixes headers and items.
    /// </summary>
    private void BuildSidebar()
    {
        Navigation.MenuItems.Clear();
        string? account = null;
        NavigationViewItem? first = null;
        foreach (var list in ViewModel.Lists)
        {
            if (list.AccountName != account)
            {
                account = list.AccountName;
                Navigation.MenuItems.Add(new NavigationViewItemHeader { Content = account });
            }

            // The list's color as a dot before its name, as in Tasks.org.
            var item = new NavigationViewItem
            {
                Tag = list,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new Ellipse { Width = 10, Height = 10, Fill = list.ColorBrush, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = list.Name, VerticalAlignment = VerticalAlignment.Center },
                    },
                },
            };
            if (list.OpenTasks > 0) item.InfoBadge = new InfoBadge { Value = list.OpenTasks };
            ToolTipService.SetToolTip(item, list.IsReadOnly ? $"{list.Name} (read-only)" : list.Name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item,
                string.Create(CultureInfo.CurrentCulture, $"{list.Name}, {list.OpenTasks} open tasks"));
            Navigation.MenuItems.Add(item);
            first ??= item;
        }

        if (first is not null) Navigation.SelectedItem = first;
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: TaskListViewModel list }) ViewModel.Show(list);
    }

    private void OnPaneToggleRequested(TitleBar sender, object args) => Navigation.IsPaneOpen = !Navigation.IsPaneOpen;
}
