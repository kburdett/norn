using Microsoft.UI.Xaml;
using Norn.App.ViewModels;
using Norn.Data;

namespace Norn.App;

public partial class App : Application
{
    private MainWindow? _window;
    private PimStore? _store;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => AppPaths.WriteCrashLog(e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _store = PimStore.Open(AppPaths.Database);
        var viewModel = new MainViewModel(_store, TimeProvider.System);
        _window = new MainWindow(viewModel);
        _window.Closed += (_, _) => _store.Dispose();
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
