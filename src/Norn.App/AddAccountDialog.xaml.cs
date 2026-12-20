using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Norn.App.Services;
using Norn.Sync.CalDav;

namespace Norn.App;

/// <summary>Asks for a server, user name and app password, then adds the account and syncs it.</summary>
public sealed partial class AddAccountDialog : ContentDialog
{
    private readonly AccountsService _accounts;

    public AddAccountDialog(AccountsService accounts)
    {
        _accounts = accounts;
        InitializeComponent();
    }

    /// <summary>The first sync of the new account, once it has been added.</summary>
    public SyncSummary? Result { get; private set; }

    private void OnInputChanged(object sender, object e) =>
        IsPrimaryButtonEnabled = ServerBox.Text.Trim().Length > 0 && UserBox.Text.Trim().Length > 0 && PasswordInput.Password.Length > 0;

    private async void OnConnectClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // Keep the dialog open while connecting; it closes when the deferral completes, unless cancelled.
        ContentDialogButtonClickDeferral deferral = args.GetDeferral();
        SetBusy(true);
        try
        {
            Uri url = CalDavAccounts.ParseServerUrl(ServerBox.Text);
            Result = await _accounts.AddAccountAsync(url, UserBox.Text.Trim(), PasswordInput.Password);
        }
        catch (Exception ex) when (ex is CalDavException or ArgumentException or FormatException or COMException)
        {
            args.Cancel = true;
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
        ServerBox.IsEnabled = UserBox.IsEnabled = PasswordInput.IsEnabled = !busy;
        IsPrimaryButtonEnabled = !busy;
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }
}
