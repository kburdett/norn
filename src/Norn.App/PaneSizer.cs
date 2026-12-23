using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Norn.App;

/// <summary>
/// A grip on the left edge of a side pane: drag it to resize the pane, or focus it and use the
/// arrow keys (Home and End for the smallest and largest). Raises <see cref="Committed"/> when a
/// resize finishes, so the width can be remembered.
/// </summary>
public sealed partial class PaneSizer : ContentControl
{
    private const double KeyStep = 24;
    private bool _dragging;
    private double _startX;
    private double _startWidth;

    public PaneSizer()
    {
        Width = 8;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        // Something to press: ContentControl's template doesn't draw its own Background, so without
        // this no pointer input arrives.
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Content = new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        AutomationProperties.SetName(this, "Resize details pane (Left and Right arrow keys)");
    }

    /// <summary>The pane whose width this changes (it sits to the sizer's right).</summary>
    public FrameworkElement? Target { get; set; }

    public double MinimumWidth { get; set; } = 320;

    /// <summary>Works out the largest width allowed right now (e.g. leaving room for the list).</summary>
    public Func<double>? MaximumWidth { get; set; }

    /// <summary>A resize finished, with the pane's new width.</summary>
    public event EventHandler<double>? Committed;

    private void Resize(double width)
    {
        if (Target is null) return;
        double max = Math.Max(MinimumWidth, MaximumWidth?.Invoke() ?? double.PositiveInfinity);
        Target.Width = Math.Clamp(width, MinimumWidth, max);
    }

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (Target is null) return;
        _dragging = CapturePointer(e.Pointer);
        _startX = e.GetCurrentPoint(null).Position.X;
        _startWidth = Target.ActualWidth;
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (!_dragging) return;
        // The pane is on the right: dragging left makes it wider.
        Resize(_startWidth - (e.GetCurrentPoint(null).Position.X - _startX));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (!_dragging) return;
        _dragging = false;
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        if (Target is not null) Committed?.Invoke(this, Target.Width);
    }

    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        if (_dragging && Target is not null) Committed?.Invoke(this, Target.Width);
        _dragging = false;
    }

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (Target is null) return;
        double? width = e.Key switch
        {
            Windows.System.VirtualKey.Left => Target.ActualWidth + KeyStep,
            Windows.System.VirtualKey.Right => Target.ActualWidth - KeyStep,
            Windows.System.VirtualKey.Home => MinimumWidth,
            Windows.System.VirtualKey.End => MaximumWidth?.Invoke() ?? Target.ActualWidth,
            _ => null,
        };
        if (width is null) return;
        Resize(width.Value);
        e.Handled = true;
        Committed?.Invoke(this, Target.Width);
    }
}
