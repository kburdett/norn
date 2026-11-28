using Microsoft.UI.Xaml;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Data;

namespace Norn.App;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => AppPaths.WriteCrashLog(e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Two connections: this one for the UI's reads, and the accounts service's for writes
        // (syncing runs off the UI thread).
        // Both live as long as the window.
        var store = PimStore.Open(AppPaths.Database);
        var accounts = new AccountsService(AppPaths.Database, new WindowsCredentialStore());
        var viewModel = new MainViewModel(store, accounts, TimeProvider.System);
        _window = new MainWindow(viewModel);
        _window.Closed += (_, _) =>
        {
            accounts.Dispose();
            store.Dispose();
        };
        _window.Activate();

        // CI smoke test (NORN_SMOKE_TEST=1): render, then exit 0. A crash on the way exits
        // non-zero, which is what catches Native AOT problems a clean build doesn't.
        if (Environment.GetEnvironmentVariable("NORN_SMOKE_TEST") == "1")
        {
            var timer = _window.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(2);
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _window.Close();
            };
            timer.Start();
        }
    }
}
