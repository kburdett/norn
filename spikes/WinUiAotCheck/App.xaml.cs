using Microsoft.UI.Xaml;

namespace WinUiCheck;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        var errorFile = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault() + ".error.txt";
        UnhandledException += (_, e) => File.WriteAllText(errorFile, $"Application.UnhandledException: {e.Exception}\nMessage: {e.Message}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => File.AppendAllText(errorFile, $"\nAppDomain: {e.ExceptionObject}");
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
        var marker = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault();
        var timer = _window.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var items = ((MainWindow)_window).ItemCount;
            if (marker is not null)
                File.WriteAllText(marker, $"ok runtime={Environment.Version} aot={!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported} items={items}");
            _window.Close();
        };
        timer.Start();
    }
}

