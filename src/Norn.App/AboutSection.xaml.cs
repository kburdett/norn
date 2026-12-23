using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Norn.App.Services;
using Norn.App.ViewModels;
using Windows.System;

namespace Norn.App;

/// <summary>The settings page's About section: Norn's version and build, and its updates.</summary>
public sealed partial class AboutSection : UserControl
{
    public AboutSection()
    {
        InitializeComponent();
        Loaded += (_, _) => ViewModel.CheckOnOpenAsync().Forget();
        // The view model outlives the page: without this, each page opened would stay bound to it.
        Unloaded += (_, _) => Bindings.StopTracking();
    }

    /// <summary>Set by <see cref="Attach"/>, before the section is ever shown.</summary>
    public UpdateViewModel ViewModel { get; private set; } = null!;

    public void Attach(UpdateViewModel viewModel) => ViewModel = viewModel;

    private void OnReleaseClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Update is { } update) Launcher.LaunchUriAsync(update.ReleasePage).AsTask().Forget();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e) => SettingsPage.Copy(sender, UpdateViewModel.BuildReport);
}
