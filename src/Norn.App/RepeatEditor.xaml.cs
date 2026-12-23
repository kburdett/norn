using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Norn.App.ViewModels;

namespace Norn.App;

/// <summary>The repeat editor's controls. Made anew each time its flyout opens, so it never shows an earlier draft.</summary>
public sealed partial class RepeatEditor : UserControl
{
    public RepeatEditor(RepeatEditorViewModel viewModel, bool canStop)
    {
        ViewModel = viewModel;
        CanStop = canStop;
        InitializeComponent();
        EndDatePicker.FirstDayOfWeek = Windows.System.UserProfile.GlobalizationPreferences.WeekStartsOn;
    }

    public RepeatEditorViewModel ViewModel { get; }

    /// <summary>The task repeats now.</summary>
    public bool CanStop { get; }

    public event EventHandler? SaveRequested;

    /// <summary>"Don't repeat".</summary>
    public event EventHandler? StopRequested;

    private void OnSaveClick(object sender, RoutedEventArgs e) => SaveRequested?.Invoke(this, EventArgs.Empty);

    private void OnStopClick(object sender, RoutedEventArgs e) => StopRequested?.Invoke(this, EventArgs.Empty);
}
