using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Norn.App.Services;
using Norn.App.ViewModels;

namespace Norn.App;

/// <summary>The settings page; its account actions ask first, since they discard or remove data.</summary>
public sealed partial class SettingsPage : UserControl
{
    public SettingsPage(SettingsViewModel viewModel, MainViewModel main)
    {
        ViewModel = viewModel;
        Main = main;
        InitializeComponent();
    }

    public SettingsViewModel ViewModel { get; }

    private MainViewModel Main { get; }

    private async void OnAddAccountClick(object sender, RoutedEventArgs e)
    {
        var dialog = new AddAccountDialog(Main.Accounts) { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
        if (dialog.Result is { } firstSync) Main.OnAccountAdded(firstSync); // refreshes this page too
    }

    private async void OnEditClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRowViewModel account) return;
        var dialog = new EditAccountDialog(Main.Accounts, account) { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
        if (dialog.SavedName is { } name) Main.OnAccountEdited(name);
    }

    private async void OnRebuildClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRowViewModel account) return;
        var pending = Main.CountPendingChanges(account.Id);
        var warning = pending == 0
            ? "Norn's copy of this account's tasks will be thrown away and downloaded again from the server."
            : $"Norn's copy will be thrown away and downloaded again. {pending} change(s) made here haven't synced yet and will be lost. To keep them, cancel and use Sync first.";
        if (await ConfirmAsync($"Rebuild {account.Name} from the server?", warning, "Rebuild")) await Main.RebuildAccountAsync(account.Id, account.Name);
    }

    private async void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRowViewModel account) return;
        var pending = Main.CountPendingChanges(account.Id);
        var warning = "Its lists and tasks are removed from Norn, and its password from Credential Manager. Nothing on the server changes."
            + (pending == 0 ? "" : $" {pending} change(s) made here haven't synced yet and will be lost.");
        if (await ConfirmAsync($"Remove {account.Name}?", warning, "Remove")) await Main.RemoveAccountAsync(account.Id, account.Name);
    }

    private void OnOpenLogsClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(SettingsViewModel.LogFolder);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{SettingsViewModel.LogFolder}\"") { UseShellExecute = true });
    }

    private void OnCopyReportClick(object sender, RoutedEventArgs e) => Copy(sender, ViewModel.DiagnosticReport());

    private void OnCopyMcpPathClick(object sender, RoutedEventArgs e) => Copy(sender, SettingsViewModel.McpCommand);

    /// <summary>Puts <paramref name="text"/> on the clipboard; the button says "Copied" for a moment.</summary>
    private static void Copy(object sender, string text)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        if (sender is Button { Content: string label } button && label != "Copied") // a second click within the moment
        {
            button.Content = "Copied";
            ResetCopyButtonAsync(button, label).Forget();
        }
    }

    private static async Task ResetCopyButtonAsync(Button button, string label)
    {
        await Task.Delay(2000); // continues on the UI thread
        button.Content = label;
    }

    private async Task<bool> ConfirmAsync(string title, string message, string action)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
