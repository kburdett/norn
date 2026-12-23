using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Norn.App.Services;
using Windows.Graphics;

namespace Norn.App;

/// <summary>Fitting the window's parts to its size, and remembering that size and position (design: "Window sizes").</summary>
public sealed partial class MainWindow
{
    /// <summary>Narrower than this, the sidebar is icons only, and opens over the task list.</summary>
    private const double SidebarWidth = 1000;

    /// <summary>Narrower than this, the detail pane goes over the task list, not beside it.</summary>
    private const double SideBySideWidth = 800;

    /// <summary>What the task list keeps when the detail pane is beside it.</summary>
    private const double ListWidth = 360;

    /// <summary>With less of the list than this left in view beside it, the detail pane covers it all.</summary>
    private const double UsefulListWidth = 160;

    private const int SmallestWindow = 500;

    private double WindowWidth => (Content as FrameworkElement)?.ActualWidth ?? 0;

    /// <summary>The room beside the sidebar; one opened over the list takes none.</summary>
    private double ContentWidth => WindowWidth
        - (Navigation is { PaneDisplayMode: NavigationViewPaneDisplayMode.Left, IsPaneOpen: true } ? Navigation.OpenPaneLength : Navigation.CompactPaneLength);

    private double PreferredPaneWidth => Math.Max(DetailSizer.MinimumWidth, _settings.DetailPaneWidth ?? 380);

    /// <summary>Whether the sidebar was open when the window was last wide enough for it: the user may have closed it.</summary>
    private bool _sidebarOpenWhenWide = true;

    private void ArrangeForWidth()
    {
        if (WindowWidth <= 0) return;
        bool wide = WindowWidth >= SidebarWidth;
        if (wide != (Navigation.PaneDisplayMode == NavigationViewPaneDisplayMode.Left))
        {
            if (!wide) _sidebarOpenWhenWide = Navigation.IsPaneOpen;
            Navigation.PaneDisplayMode = wide ? NavigationViewPaneDisplayMode.Left : NavigationViewPaneDisplayMode.LeftCompact;
            Navigation.IsPaneOpen = wide && _sidebarOpenWhenWide;
        }
        double side = WindowWidth >= SideBySideWidth ? 32 : 16;
        TaskViewGrid.Padding = new Thickness(side, 16, side, 0);
        ArrangeDetail();
    }

    /// <summary>
    /// Puts the detail pane beside the task list, or over it in a small window. The width the user
    /// chose is kept for when there's room for it again.
    /// </summary>
    private void ArrangeDetail()
    {
        bool open = ViewModel.HasDetail;
        bool beside = WindowWidth >= SideBySideWidth;
        bool covers = !beside && ContentWidth - PreferredPaneWidth < UsefulListWidth;
        Grid.SetColumn(DetailPane, beside ? 1 : 0);
        Grid.SetColumnSpan(DetailPane, beside ? 1 : 2);
        DetailPane.HorizontalAlignment = covers ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        DetailPane.Width = covers ? double.NaN
            : beside ? Math.Clamp(PreferredPaneWidth, DetailSizer.MinimumWidth, Math.Max(DetailSizer.MinimumWidth, ContentWidth - ListWidth))
            : PreferredPaneWidth;
        DetailBacking.Visibility = beside ? Visibility.Collapsed : Visibility.Visible;
        DetailPane.Translation = new Vector3(0, 0, beside ? 0 : 32); // over the list, it has a shadow
        DetailSizer.Visibility = open && beside ? Visibility.Visible : Visibility.Collapsed;

        // A list that's covered is hidden too, so the keyboard can't wander off into it.
        bool hidesList = open && covers;
        bool wasShown = TaskViewGrid.Visibility == Visibility.Visible;
        TaskViewGrid.Visibility = hidesList || ViewModel.IsSettingsOpen ? Visibility.Collapsed : Visibility.Visible;
        if (hidesList && wasShown)
            DispatcherQueue.Run(DispatcherQueuePriority.Low, () => DetailCloseButton.Focus(FocusState.Programmatic));
    }

    // ---- The window's size and position ----

    private double Scale => GetDpiForWindow(Win32Interop.GetWindowFromWindowId(AppWindow.Id)) / 96.0;

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetDpiForWindow(nint window);

    /// <summary>
    /// The window's own presenter, set rather than read from AppWindow: under Native AOT what that
    /// returns isn't recognized as an OverlappedPresenter.
    /// </summary>
    private readonly OverlappedPresenter _presenter = OverlappedPresenter.Create();

    private WindowPlacement _placement = new();
    private bool _maximizeWhenShown;

    /// <summary>Opens the window as it was last left, or at its usual size; always within a screen that's there now.</summary>
    private void RestorePlacement()
    {
        AppWindow.SetPresenter(_presenter);
        _placement = _settings.Window ?? new WindowPlacement();
        if (_placement is { X: { } x, Y: { } y })
            AppWindow.Move(new PointInt32(x, y)); // first, so that the scale is that screen's
        double scale = Scale;
        RectInt32 screen = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        int width = Math.Min((int)(Math.Max(SmallestWindow, _placement.Width) * scale), screen.Width);
        int height = Math.Min((int)(Math.Max(SmallestWindow, _placement.Height) * scale), screen.Height);
        AppWindow.Resize(new SizeInt32(width, height));
        if (_placement is { X: { } left, Y: { } top })
        {
            int border = (int)(8 * scale); // invisible, and off the screen in a window against its edge
            AppWindow.Move(new PointInt32(
                Math.Clamp(left, screen.X - border, Math.Max(screen.X - border, screen.X + screen.Width - width + border)),
                Math.Clamp(top, screen.Y, Math.Max(screen.Y, screen.Y + screen.Height - height + border))));
        }
        _maximizeWhenShown = _placement.IsMaximized; // not yet: that would show a window started in the notification area
        SetSmallestSize();
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidPositionChange || e.DidSizeChange || e.DidPresenterChange) NotePlacement();
        };
    }

    /// <summary>The smallest size is in the screen's pixels, so it changes with the scale.</summary>
    private void SetSmallestSize()
    {
        _presenter.PreferredMinimumWidth = (int)(SmallestWindow * Scale);
        _presenter.PreferredMinimumHeight = (int)(SmallestWindow * Scale);
    }

    private void MaximizeIfItWas()
    {
        if (!_maximizeWhenShown) return;
        _maximizeWhenShown = false;
        _presenter.Maximize();
    }

    /// <summary>Maximized, the size to go back to stays as it was; minimized, nothing changes.</summary>
    private void NotePlacement()
    {
        if (_maximizeWhenShown) return;
        switch (_presenter.State)
        {
            case OverlappedPresenterState.Maximized:
                _placement = _placement with { IsMaximized = true };
                break;
            case OverlappedPresenterState.Restored:
                double scale = Scale;
                _placement = new WindowPlacement
                {
                    X = AppWindow.Position.X,
                    Y = AppWindow.Position.Y,
                    Width = Math.Round(AppWindow.Size.Width / scale),
                    Height = Math.Round(AppWindow.Size.Height / scale),
                };
                break;
        }
    }

    /// <summary>Saves the window's size and position, if they changed: when it closes, to the notification area or for good.</summary>
    public void SavePlacement()
    {
        if (_placement == (_settings.Window ?? new WindowPlacement())) return;
        _settings.Window = _placement;
        _settings.Save();
    }
}
