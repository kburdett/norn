using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Norn.App.Services;
using Norn.Updates;

namespace Norn.App.ViewModels;

/// <summary>What Norn is doing about updates.</summary>
public enum UpdateStage
{
    /// <summary>Not checked yet.</summary>
    Unknown,
    Checking,
    UpToDate,
    Available,
    Downloading,

    /// <summary>The installer is running; it quits Norn when it's ready.</summary>
    Installing,
    CheckFailed,

    /// <summary>The download or the installer failed; the update can be tried again.</summary>
    InstallFailed,
}

/// <summary>
/// Settings' About section (design: "Updating"): this build, whether there's a newer one, and installing it.
/// One lives as long as Norn, shared by the section and the checks it makes itself, so a download
/// carries on when Settings closes. Used on the UI thread only.
/// </summary>
public sealed partial class UpdateViewModel : ObservableObject, IDisposable
{
    // After startup, out of its way; the later ones only follow a failure, since Norn often starts
    // at sign-in, before the network is up.
    private static readonly TimeSpan[] s_startupChecks =
        [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)];

    /// <summary>How long Norn stays open before it checks again.</summary>
    private static readonly TimeSpan s_checkEvery = TimeSpan.FromDays(1);

    /// <summary>How often it looks whether that's due: one day-long wait would stand still while the PC sleeps.</summary>
    private static readonly TimeSpan s_lookEvery = TimeSpan.FromHours(1);

    private readonly IUpdateInstaller _installer;
    private readonly GitHubUpdates _updates;
    private readonly Version _current;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _closing = new();
    private readonly CancellationToken _quitting; // usable after _closing is disposed

    /// <param name="handler">Sends the requests to GitHub; disposed with this.</param>
    /// <param name="current">The running version (<see cref="CurrentVersion"/>, but for tests).</param>
    public UpdateViewModel(IUpdateInstaller installer, HttpMessageHandler handler, Version current, TimeProvider clock)
    {
        _installer = installer;
        _current = current;
        _clock = clock;
        _quitting = _closing.Token;
        _updates = new GitHubUpdates(current, handler, clock);
    }

    // ---- This build ----

    private static readonly Assembly s_assembly = typeof(UpdateViewModel).Assembly;

    /// <summary>0.1.0: three parts, like a release's.</summary>
    public static Version CurrentVersion { get; } = ReleaseVersion.Normalize(s_assembly.GetName().Version ?? new Version(0, 0, 0));

    /// <summary>"Version 0.1.0".</summary>
    public static string VersionText => $"Version {CurrentVersion}";

    /// <summary>The commit it was built from ("e9d24dc4b0…"), which the SDK adds to the version after a "+".</summary>
    public static string Commit { get; } =
        s_assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+') is [_, { Length: > 0 } commit]
            ? commit
            : "unknown";

    /// <summary>"Release, x64, Native AOT".</summary>
    public static string Build { get; } = string.Join(", ",
        s_assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? "unknown",
        RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        RuntimeFeature.IsDynamicCodeSupported ? "JIT" : "Native AOT");

    public static string Runtime { get; } = RuntimeInformation.FrameworkDescription;

    public static string Windows { get; } = Environment.OSVersion.Version.ToString();

    /// <summary>Build information, for the page.</summary>
    public static string BuildText => $"Commit {Commit}\n{Build}\n{Runtime}, Windows {Windows}";

    /// <summary>For the clipboard, and a bug report.</summary>
    public static string BuildReport =>
        $"Norn {CurrentVersion}\nCommit: {Commit}\nBuild: {Build}\nRuntime: {Runtime}\nWindows: {Windows}";

    // ---- Updating ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusTitle), nameof(StatusDetail), nameof(IsBusy),
        nameof(HasUpdate), nameof(CanInstall), nameof(MustDownloadByHand), nameof(IsDownloading))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(InstallCommand))]
    public partial UpdateStage Stage { get; private set; }

    /// <summary>How much of the installer has arrived, 0 to 100.</summary>
    [ObservableProperty]
    public partial double DownloadPercent { get; private set; }

    /// <summary>The newer release, once found.</summary>
    public AvailableUpdate? Update { get; private set; }

    private string _problem = "";
    private DateTimeOffset _checkedAt;

    public bool IsBusy => Stage is UpdateStage.Checking or UpdateStage.Downloading or UpdateStage.Installing;

    public bool IsDownloading => Stage == UpdateStage.Downloading;

    public bool HasUpdate => Update is not null;

    public bool IsInstalledCopy => _installer.IsInstalledCopy;

    /// <summary>There's an update, and this copy can install it.</summary>
    public bool CanInstall => HasUpdate && IsInstalledCopy;

    /// <summary>There's an update, but this copy didn't come from the installer (see <see cref="IUpdateInstaller"/>).</summary>
    public bool MustDownloadByHand => HasUpdate && !IsInstalledCopy;

    public string StatusTitle => Stage switch
    {
        UpdateStage.Checking => "Checking for updates…",
        UpdateStage.UpToDate => "Norn is up to date",
        UpdateStage.Available => $"Norn {Update?.Version} is available",
        UpdateStage.Downloading => $"Downloading Norn {Update?.Version}…",
        UpdateStage.Installing => $"Installing Norn {Update?.Version}…",
        UpdateStage.CheckFailed => "Couldn't check for updates",
        UpdateStage.InstallFailed => $"Couldn't install Norn {Update?.Version}",
        _ => "Updates",
    };

    public string StatusDetail => Stage switch
    {
        UpdateStage.UpToDate => $"Checked at {Phrases.Time(_checkedAt)}",
        UpdateStage.Available when CanInstall => $"Norn closes to install it, then opens again. Your tasks and settings stay. The download is {Megabytes}.",
        UpdateStage.Available => "This copy of Norn wasn't set up by its installer, so it can't update itself. Get the new version from GitHub.",
        UpdateStage.Downloading => $"{Megabytes} from GitHub",
        UpdateStage.Installing => "Norn will close, then open again.",
        UpdateStage.CheckFailed or UpdateStage.InstallFailed => _problem,
        _ => "",
    };

    private string Megabytes => string.Create(CultureInfo.CurrentCulture, $"{(Update?.Size ?? 0) / 1_000_000.0:N0} MB");

    private bool CanCheck => !IsBusy;

    /// <summary>The latest check, which may still be running.</summary>
    private Task _check = Task.CompletedTask;

    /// <summary>Asks GitHub for the latest release, or waits for the check that's already doing so.</summary>
    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckAsync()
    {
        if (!IsBusy) _check = AskAsync();
        return _check;
    }

    private async Task AskAsync()
    {
        Stage = UpdateStage.Checking;
        try
        {
            AvailableUpdate? found = await _updates.CheckAsync(_quitting);
            Update = found;
            _checkedAt = _clock.GetUtcNow();
            Stage = found is null ? UpdateStage.UpToDate : UpdateStage.Available;
            AppLog.For("Norn.Updates").UpdateChecked(_current, found?.Version);
        }
        catch (UpdateException ex)
        {
            Fail(UpdateStage.CheckFailed, ex);
        }
        catch (OperationCanceledException) when (_quitting.IsCancellationRequested)
        {
            // Norn is quitting.
        }
    }

    /// <summary>
    /// The page was opened: checks, unless a check has already answered. Settings is opened for other
    /// reasons too, so it doesn't ask GitHub every time; the button does.
    /// </summary>
    public Task CheckOnOpenAsync() => Stage is UpdateStage.Unknown or UpdateStage.CheckFailed ? CheckAsync() : Task.CompletedTask;

    /// <summary>
    /// The check after startup: quiet, and tried again a few times if GitHub can't be reached.
    /// </summary>
    /// <returns>The update to tell the user about, or null: there's none, or the About section got there first.</returns>
    public async Task<AvailableUpdate?> CheckAfterStartupAsync()
    {
        try
        {
            foreach (TimeSpan delay in s_startupChecks)
            {
                await Task.Delay(delay, _clock, _quitting);
                if (delay == s_startupChecks[0]) await Task.Run(_installer.DeleteOldDownloads, _quitting);
                // The About section has checked, or is at it: the user knows, or is about to.
                if (Stage is not (UpdateStage.Unknown or UpdateStage.CheckFailed)) return null;
                await CheckAsync();
                if (Stage != UpdateStage.CheckFailed) return Update;
            }
        }
        catch (OperationCanceledException)
        {
            // Norn is quitting.
        }
        return null;
    }

    /// <summary>
    /// The checks after that one, for a Norn that's left open: about a day after the last answer, and
    /// hourly from then on if GitHub can't be reached.
    /// </summary>
    /// <returns>The next update the user hasn't heard of, once there is one; null when Norn quits.</returns>
    public async Task<AvailableUpdate?> CheckDailyAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(s_lookEvery, _clock, _quitting);
                TimeSpan since = _clock.GetUtcNow() - _checkedAt;
                // Less than none: the PC's clock was put back.
                if (IsBusy || (since >= TimeSpan.Zero && since < s_checkEvery)) continue;

                AvailableUpdate? known = Update;
                await CheckAsync();
                if (Stage == UpdateStage.CheckFailed && known is not null) Stage = UpdateStage.Available; // it can still be installed
                if (Update is { } found && found.Version != known?.Version) return found;
            }
        }
        catch (OperationCanceledException)
        {
            return null; // Norn is quitting.
        }
    }

    private bool CanStartInstall => CanInstall && !IsBusy;

    /// <summary>Downloads the update, checks it, and starts its installer, which quits Norn.</summary>
    [RelayCommand(CanExecute = nameof(CanStartInstall))]
    private async Task InstallAsync()
    {
        if (!CanStartInstall || Update is not { } update) return;
        DownloadPercent = 0;
        Stage = UpdateStage.Downloading;
        try
        {
            string folder = _installer.CreateDownloadFolder();
            Progress<double> progress = new(fraction => DownloadPercent = fraction * 100); // reports on the UI thread
            string installer = await _updates.DownloadAsync(update, folder, progress, _quitting);
            _quitting.ThrowIfCancellationRequested(); // quit meanwhile: don't start it after all
            Stage = UpdateStage.Installing;
            AppLog.For("Norn.Updates").UpdateInstalling(update.Version);
            int code = await _installer.RunAsync(installer, _quitting);
            // Normally Norn has quit long before it ends. Still here, so it was cancelled or failed.
            throw new UpdateException($"The installer stopped without updating Norn (code {code}).");
        }
        catch (UpdateException ex)
        {
            Fail(UpdateStage.InstallFailed, ex);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            Fail(UpdateStage.InstallFailed, ex);
        }
        catch (OperationCanceledException) when (_quitting.IsCancellationRequested)
        {
            // Norn is quitting: for the installer, usually.
        }
    }

    /// <summary>The notification's button: installs the update, finding it first if Norn wasn't running when it was clicked.</summary>
    public async Task InstallFromNotificationAsync()
    {
        if (!HasUpdate) await CheckAsync();
        await InstallAsync(); // does nothing if there's none, or it's already under way
    }

    private void Fail(UpdateStage stage, Exception ex)
    {
        _problem = ex.Message;
        Stage = stage;
        AppLog.For("Norn.Updates").UpdateFailed(stage, ex.Message, ex.InnerException?.GetType().Name ?? "no inner error");
    }

    /// <summary>Norn is quitting: stops a check or download, not an installer that's running.</summary>
    public void Dispose()
    {
        if (_quitting.IsCancellationRequested) return;
        _closing.Cancel();
        _updates.Dispose();
        _closing.Dispose();
    }
}
