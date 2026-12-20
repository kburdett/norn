using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.App;

/// <summary>
/// Edits an account's display name, user name and password, with "Test connection" to check the
/// details as typed without saving them.
/// </summary>
public sealed partial class EditAccountDialog : ContentDialog
{
    private readonly AccountsService _accounts;
    private readonly AccountRowViewModel _account;

    public EditAccountDialog(AccountsService accounts, AccountRowViewModel account)
    {
        ArgumentNullException.ThrowIfNull(account);
        _accounts = accounts;
        _account = account;
        InitializeComponent();
        NameBox.Text = account.Name;
        UserBox.Text = account.UserName;
        ServerText.Text = account.ServerUrl;
    }

    /// <summary>The account's name after saving; null if nothing was saved.</summary>
    public string? SavedName { get; private set; }

    private void OnInputChanged(object sender, object e)
    {
        ResultBar.IsOpen = false; // a result is about the details it tested
        IsPrimaryButtonEnabled = NameBox.Text.Trim().Length > 0 && UserBox.Text.Trim().Length > 0;
    }

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true, "Connecting…");
        try
        {
            ConnectionCheck check = await _accounts.TestConnectionAsync(_account.Id, UserBox.Text, PasswordInput.Password);
            string lists = check.TaskLists == 1 ? "1 task list" : $"{check.TaskLists} task lists";
            if (check.SameAccount) Show(InfoBarSeverity.Success, "Connected", $"Signed in and found {lists}.");
            else Show(InfoBarSeverity.Warning, "Connected to a different account",
                $"Signed in and found {lists}, but this isn't the account Norn has. To use it, add it as a new account.");
        }
        catch (Exception ex) when (ex is CalDavException or InvalidOperationException or CredentialStoreException)
        {
            Show(InfoBarSeverity.Error, "Couldn't connect", ex.Message);
        }
        finally
        {
            SetBusy(false, "");
        }
    }

    private async void OnSaveClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // Keep the dialog open while checking; it closes when the deferral completes, unless cancelled.
        ContentDialogButtonClickDeferral deferral = args.GetDeferral();
        SetBusy(true, "Saving…");
        try
        {
            await _accounts.UpdateAccountAsync(_account.Id, NameBox.Text.Trim(), UserBox.Text, PasswordInput.Password);
            SavedName = NameBox.Text.Trim();
        }
        catch (Exception ex) when (ex is CalDavException or InvalidOperationException or ArgumentException or CredentialStoreException)
        {
            args.Cancel = true;
            Show(InfoBarSeverity.Error, "Couldn't save", ex.Message);
        }
        finally
        {
            SetBusy(false, "");
            deferral.Complete();
        }
    }

    private void Show(InfoBarSeverity severity, string title, string message)
    {
        ResultBar.Severity = severity;
        ResultBar.Title = title;
        ResultBar.Message = message;
        ResultBar.IsOpen = true;
    }

    private void SetBusy(bool busy, string text)
    {
        if (busy) ResultBar.IsOpen = false;
        NameBox.IsEnabled = UserBox.IsEnabled = PasswordInput.IsEnabled = TestButton.IsEnabled = !busy;
        IsPrimaryButtonEnabled = !busy && NameBox.Text.Trim().Length > 0 && UserBox.Text.Trim().Length > 0;
        BusyText.Text = text;
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }
}
