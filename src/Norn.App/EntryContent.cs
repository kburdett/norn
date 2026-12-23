using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Norn.App;

/// <summary>
/// A sidebar entry's name, with a lock after it for a read-only list. A name too long to fit ends in
/// "…" rather than mid-letter, and the lock stays in view.
/// </summary>
internal sealed partial class EntryContent : Grid
{
    private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis };

    // The entry's accessible name and tooltip say "read-only", so the icon itself is left out.
    private readonly FontIcon _lock = new() { Glyph = "\uE72E", FontSize = 12, Opacity = 0.8, Visibility = Visibility.Collapsed };

    public EntryContent()
    {
        ColumnSpacing = 6;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        SetColumn(_lock, 1);
        AutomationProperties.SetAccessibilityView(_lock, AccessibilityView.Raw);
        Children.Add(_name);
        Children.Add(_lock);
    }

    public string Text
    {
        get => _name.Text;
        set => _name.Text = value;
    }

    public bool IsLocked
    {
        get => _lock.Visibility == Visibility.Visible;
        set => _lock.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }
}
