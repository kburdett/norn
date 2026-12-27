using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Norn.App.ViewModels;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.App;

/// <summary>A list's name and color, for a new list or one there is. It stays open until the server has taken them.</summary>
public sealed partial class ListDialog : ContentDialog
{
    /// <summary>The colors' values, in the order they're shown.</summary>
    private readonly List<string> _values = [];

    /// <summary>The swatch for a color from the picker, last; null until one is picked.</summary>
    private Ellipse? _custom;

    /// <summary>Set while the picker is given a color to start at, which isn't the user picking one.</summary>
    private bool _isOpening;
    private readonly Func<string, string?, Task> _save;

    /// <param name="color">The list's color as the server has it; empty for none.</param>
    /// <param name="save">Saves the name and the color, which is null if none is chosen.</param>
    public ListDialog(string title, string action, string name, string color, Func<string, string?, Task> save)
    {
        _save = save;
        InitializeComponent();
        Title = title;
        PrimaryButtonText = action;
        (IReadOnlyList<ListColorChoice> choices, int selected) = ListColors.For(color);
        foreach (ListColorChoice choice in choices) AddSwatch(choice);
        Colors.SelectedIndex = selected;
        NameBox.Text = name;
        NameBox.SelectAll();
        ShowCanSave();
    }

    private Ellipse AddSwatch(ListColorChoice choice)
    {
        Ellipse swatch = new() { Width = 24, Height = 24, Fill = Bind.ListDot(choice.Value) };
        GridViewItem item = new()
        {
            Content = swatch,
            Width = 40,
            Height = 40,
            MinWidth = 40,
            MinHeight = 40,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(item, choice.Name);
        ToolTipService.SetToolTip(item, choice.Name);
        Colors.Items.Add(item);
        _values.Add(choice.Value);
        return swatch;
    }

    /// <summary>The picker starts at the color chosen so far.</summary>
    private void OnPickerOpening(object? sender, object e)
    {
        if (Colors.SelectedIndex < 0 || Bind.ListDot(_values[Colors.SelectedIndex]) is not SolidColorBrush { Color: var color }) return;
        _isOpening = true;
        Picker.Color = color;
        _isOpening = false;
    }

    private void OnColorPicked(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (_isOpening) return;
        string value = $"#{args.NewColor.R:X2}{args.NewColor.G:X2}{args.NewColor.B:X2}";
        if (_custom is null) _custom = AddSwatch(new ListColorChoice("Custom color", value));
        _custom.Fill = Bind.ListDot(value);
        _values[^1] = value;
        Colors.SelectedIndex = _values.Count - 1;
    }

    private void OnNameChanged(object sender, TextChangedEventArgs e)
    {
        ErrorBar.IsOpen = false; // it was about the name before
        ShowCanSave();
    }

    private void ShowCanSave() => IsPrimaryButtonEnabled = BusyPanel.Visibility == Visibility.Collapsed && NameBox.Text.Trim().Length > 0;

    private async void OnSaveClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // Keeps the dialog open meanwhile; it closes when the deferral completes, unless cancelled.
        ContentDialogButtonClickDeferral deferral = args.GetDeferral();
        SetBusy(true);
        try
        {
            await _save(NameBox.Text.Trim(), Colors.SelectedIndex < 0 ? null : _values[Colors.SelectedIndex]);
        }
        catch (Exception ex) when (ex is CalDavException or InvalidOperationException or CredentialStoreException)
        {
            args.Cancel = true;
            ErrorBar.Title = "Couldn't save";
            ErrorBar.Message = ex.Message;
            ErrorBar.IsOpen = true;
        }
        finally
        {
            SetBusy(false);
            deferral.Complete();
        }
    }

    private void SetBusy(bool busy)
    {
        if (busy) ErrorBar.IsOpen = false;
        NameBox.IsEnabled = Colors.IsEnabled = CustomButton.IsEnabled = !busy;
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ShowCanSave();
    }
}
