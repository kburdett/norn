using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Norn.App.ViewModels;

namespace Norn.App;

/// <summary>The bar along the window's bottom: sync, agent activity, the undo history and notifications.</summary>
public sealed partial class StatusBar : UserControl
{
    public StatusBar() => InitializeComponent();

    /// <summary>Set by <see cref="Attach"/>, before the bar is ever shown.</summary>
    public MainViewModel ViewModel { get; private set; } = null!;

    public void Attach(MainViewModel viewModel) => ViewModel = viewModel;

    private void OnSyncStatusClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.HasSyncError) FlyoutBase.ShowAttachedFlyout(SyncStatusButton);
        else ViewModel.SyncCommand.Execute(null);
    }

    private void OnSyncRetryClick(object sender, RoutedEventArgs e) => FlyoutBase.GetAttachedFlyout(SyncStatusButton)?.Hide();

    private async void OnAgentActivityOpened(object sender, object e) => await ViewModel.OpenAgentActivityAsync();

    private async void OnAgentUndoClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: AgentActivityRowViewModel row }) await ViewModel.UndoAgentActivityAsync(row);
    }
}
