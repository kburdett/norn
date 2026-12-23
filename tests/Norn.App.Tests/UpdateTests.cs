using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Updates;

namespace Norn.App.Tests;

/// <summary>The About section's view model: checking after startup and on request, and installing.</summary>
public sealed class UpdateTests : IDisposable
{
    private static readonly byte[] s_setup = Encoding.UTF8.GetBytes("a new Norn");

    private readonly FakeTimeProvider _clock = new();
    private readonly TestUiThread _ui;
    private readonly TestInstaller _installer = new();
    private string _latest = "1.1.0";
    private bool _isOnline = true;
    private byte[] _download = s_setup;
    private int _checks;
    private TaskCompletionSource? _answer; // GitHub answers once this is done

    public UpdateTests() => _ui = new TestUiThread(_clock);

    public void Dispose()
    {
        _ui.Dispose();
        _installer.Dispose();
    }

    [Fact]
    public Task AnUpdateIsFoundAfterStartup() => WithUpdatesAsync(async updates =>
    {
        Task<AvailableUpdate?> check = updates.CheckAfterStartupAsync();
        Assert.Equal(0, _checks); // not while Norn is still starting

        _clock.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(new Version(1, 1, 0), (await check)?.Version);
        Assert.Equal(UpdateStage.Available, updates.Stage);
        Assert.True(_installer.HasCleanedUp);
    });

    [Fact]
    public Task NothingIsReportedAfterStartupWhenUpToDate() => WithUpdatesAsync(async updates =>
    {
        _latest = "1.0.0";
        Task<AvailableUpdate?> check = updates.CheckAfterStartupAsync();
        _clock.Advance(TimeSpan.FromSeconds(10));

        Assert.Null(await check);
        Assert.Equal(UpdateStage.UpToDate, updates.Stage);
    });

    [Fact]
    public Task StartingOfflineTriesAgainLater() => WithUpdatesAsync(async updates =>
    {
        _isOnline = false;
        Task<AvailableUpdate?> check = updates.CheckAfterStartupAsync();
        _clock.Advance(TimeSpan.FromSeconds(10));
        await UntilAsync(() => updates.Stage == UpdateStage.CheckFailed);
        await Task.Yield(); // the wait for the next try begins

        _isOnline = true;
        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.NotNull(await check);
        Assert.Equal(2, _checks);
    });

    [Fact]
    public Task TheUserIsNotToldOfAnUpdateSettingsShowed() => WithUpdatesAsync(async updates =>
    {
        Task<AvailableUpdate?> check = updates.CheckAfterStartupAsync();
        await updates.CheckOnOpenAsync();
        _clock.Advance(TimeSpan.FromSeconds(10));

        Assert.Null(await check);
        Assert.Equal(1, _checks);
    });

    [Fact]
    public Task ANornLeftOpenChecksDaily() => WithUpdatesAsync(async updates =>
    {
        _latest = "1.0.0";
        await updates.CheckOnOpenAsync();
        Task<AvailableUpdate?> daily = updates.CheckDailyAsync();

        await PassHoursAsync(23);
        Assert.Equal(1, _checks);
        await PassHoursAsync(1);
        await UntilAsync(() => _checks == 2 && !updates.IsBusy);
        Assert.False(daily.IsCompleted); // nothing new to tell

        _latest = "1.1.0";
        await PassHoursAsync(24);
        Assert.Equal(new Version(1, 1, 0), (await daily)?.Version);
        Assert.Equal(3, _checks);
    });

    [Fact]
    public Task EachNewVersionIsReportedOnce() => WithUpdatesAsync(async updates =>
    {
        await updates.CheckOnOpenAsync(); // Settings showed 1.1.0
        Task<AvailableUpdate?> daily = updates.CheckDailyAsync();
        await PassHoursAsync(24);
        await UntilAsync(() => _checks == 2 && !updates.IsBusy);
        Assert.False(daily.IsCompleted);

        _latest = "1.2.0";
        await PassHoursAsync(24);
        Assert.Equal(new Version(1, 2, 0), (await daily)?.Version);
        Assert.Equal("Norn 1.2.0 is available", updates.StatusTitle);
    });

    [Fact]
    public Task ADailyCheckThatFailsIsRepeatedAndHidesNoUpdate() => WithUpdatesAsync(async updates =>
    {
        await updates.CheckOnOpenAsync();
        _isOnline = false;
        Task<AvailableUpdate?> daily = updates.CheckDailyAsync();
        await PassHoursAsync(24);
        await UntilAsync(() => _checks == 2 && !updates.IsBusy);
        Assert.Equal(UpdateStage.Available, updates.Stage);
        Assert.True(updates.InstallCommand.CanExecute(null));

        _isOnline = true;
        _latest = "1.2.0";
        await PassHoursAsync(1);
        Assert.Equal(new Version(1, 2, 0), (await daily)?.Version);
    });

    [Fact]
    public Task ADailyCheckLeavesAnInstallAlone() => WithUpdatesAsync(async updates =>
    {
        await updates.CheckOnOpenAsync();
        Task install = updates.InstallCommand.ExecuteAsync(null);
        await UntilAsync(() => updates.Stage == UpdateStage.Installing);
        Task<AvailableUpdate?> daily = updates.CheckDailyAsync();
        await PassHoursAsync(30);

        Assert.Equal(1, _checks);
        Assert.Equal(UpdateStage.Installing, updates.Stage);
        updates.Dispose();
        await install;
        Assert.Null(await daily);
    });

    [Fact]
    public Task QuittingEndsTheStartupCheck() => WithUpdatesAsync(async updates =>
    {
        Task<AvailableUpdate?> check = updates.CheckAfterStartupAsync();
        updates.Dispose();

        Assert.Null(await check);
    });

    [Fact]
    public Task AFailedCheckSaysWhyAndCanBeRepeated() => WithUpdatesAsync(async updates =>
    {
        _isOnline = false;
        await updates.CheckCommand.ExecuteAsync(null);
        Assert.Equal(UpdateStage.CheckFailed, updates.Stage);
        Assert.Contains("connection", updates.StatusDetail, StringComparison.Ordinal);

        _isOnline = true;
        await updates.CheckCommand.ExecuteAsync(null);
        Assert.Equal("Norn 1.1.0 is available", updates.StatusTitle);
    });

    [Fact]
    public Task InstallingRunsTheDownloadedInstaller() => WithUpdatesAsync(async updates =>
    {
        await updates.CheckOnOpenAsync();
        Assert.True(updates.InstallCommand.CanExecute(null));

        Task install = updates.InstallCommand.ExecuteAsync(null);
        await UntilAsync(() => _installer.Ran is not null);

        Assert.Equal(s_setup, _installer.Ran);
        Assert.Equal(UpdateStage.Installing, updates.Stage);
        Assert.False(updates.CheckCommand.CanExecute(null));
        updates.Dispose(); // the installer quits Norn
        await install;
        Assert.Equal(UpdateStage.Installing, updates.Stage);
    });

    [Fact]
    public Task AnInstallerThatStopsIsReportedAndCanBeTriedAgain() => WithUpdatesAsync(async updates =>
    {
        await updates.CheckOnOpenAsync();
        _installer.ExitCode.SetResult(5);
        await updates.InstallCommand.ExecuteAsync(null);

        Assert.Equal(UpdateStage.InstallFailed, updates.Stage);
        Assert.Contains("code 5", updates.StatusDetail, StringComparison.Ordinal);
        Assert.True(updates.InstallCommand.CanExecute(null));
    });

    [Fact]
    public Task ADamagedDownloadIsNeverRun() => WithUpdatesAsync(async updates =>
    {
        await updates.CheckOnOpenAsync();
        _download = Encoding.UTF8.GetBytes("a bad Norn");
        await updates.InstallCommand.ExecuteAsync(null);

        Assert.Equal(UpdateStage.InstallFailed, updates.Stage);
        Assert.Null(_installer.Ran);
    });

    [Fact]
    public Task ACopyThatWasNotInstalledDoesNotUpdateItself() => WithUpdatesAsync(async updates =>
    {
        _installer.IsInstalledCopy = false;
        await updates.InstallFromNotificationAsync();

        Assert.Equal(UpdateStage.Available, updates.Stage);
        Assert.True(updates.MustDownloadByHand);
        Assert.False(updates.InstallCommand.CanExecute(null));
        Assert.Null(_installer.Ran);
    });

    [Fact]
    public Task TheNotificationsButtonChecksThenInstalls() => WithUpdatesAsync(async updates =>
    {
        _installer.ExitCode.SetResult(1);
        await updates.InstallFromNotificationAsync(); // Norn wasn't running when it was clicked

        Assert.Equal(1, _checks);
        Assert.Equal(s_setup, _installer.Ran);
    });

    [Fact]
    public Task TheNotificationsButtonWaitsForACheckInProgress() => WithUpdatesAsync(async updates =>
    {
        _installer.ExitCode.SetResult(1);
        _answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task check = updates.CheckOnOpenAsync();
        Task install = updates.InstallFromNotificationAsync();
        Assert.Equal(UpdateStage.Checking, updates.Stage);

        _answer.SetResult();
        await Task.WhenAll(check, install);

        Assert.Equal(1, _checks);
        Assert.Equal(s_setup, _installer.Ran);
    });

    [Fact]
    public Task OpeningSettingsAgainDoesNotCheckAgain() => WithUpdatesAsync(async updates =>
    {
        _latest = "1.0.0";
        await updates.CheckOnOpenAsync();
        await updates.CheckOnOpenAsync();
        Assert.Equal(1, _checks);

        await updates.CheckCommand.ExecuteAsync(null);
        Assert.Equal(2, _checks);
    });

    [Fact]
    public Task AnOldNotificationInstallsNothingOnceUpToDate() => WithUpdatesAsync(async updates =>
    {
        _latest = "1.0.0";
        await updates.InstallFromNotificationAsync();

        Assert.Equal(UpdateStage.UpToDate, updates.Stage);
        Assert.Null(_installer.Ran);
    });

    // ---- Helpers ----

    private Task WithUpdatesAsync(Func<UpdateViewModel, Task> test) => _ui.RunAsync(async () =>
    {
        using UpdateViewModel updates = new(_installer, new GitHub(Respond, () => _answer?.Task ?? Task.CompletedTask), new Version(1, 0, 0), _clock);
        await test(updates);
    });

    /// <summary>Lets the clock run hour by hour, giving each hour's look time to set the next.</summary>
    private async Task PassHoursAsync(int hours)
    {
        for (int i = 0; i < hours; i++)
        {
            _clock.Advance(TimeSpan.FromHours(1));
            await Task.Yield();
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource patience = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        patience.CancelAfter(TimeSpan.FromSeconds(20));
        while (!condition()) await Task.Delay(5, patience.Token);
    }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        if (request.RequestUri!.Host != "api.github.com") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_download) };
        _checks++;
        if (!_isOnline) throw new HttpRequestException("offline");
        string json = $$"""
            {
              "tag_name": "v{{_latest}}", "html_url": "https://github.com/kburdett/norn/releases/tag/v{{_latest}}",
              "assets": [{
                "name": "Norn-{{_latest}}-setup-x64.exe", "size": {{s_setup.Length}},
                "digest": "sha256:{{Convert.ToHexString(SHA256.HashData(s_setup))}}",
                "browser_download_url": "https://github.com/kburdett/norn/releases/download/v{{_latest}}/Norn-{{_latest}}-setup-x64.exe"
              }]
            }
            """;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
    }

    private sealed class GitHub(Func<HttpRequestMessage, HttpResponseMessage> respond, Func<Task> ready) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await ready();
            return respond(request);
        }
    }

    /// <summary>An installer that only remembers what it was given, and ends when the test says so.</summary>
    private sealed class TestInstaller : IUpdateInstaller, IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("norn-app-tests-");

        public bool IsInstalledCopy { get; set; } = true;

        public bool HasCleanedUp { get; private set; }

        public byte[]? Ran { get; private set; }

        public TaskCompletionSource<int> ExitCode { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string CreateDownloadFolder() => _folder.FullName;

        public void DeleteOldDownloads() => HasCleanedUp = true;

        public Task<int> RunAsync(string installer, CancellationToken cancellationToken)
        {
            Ran = File.ReadAllBytes(installer);
            return ExitCode.Task.WaitAsync(cancellationToken);
        }

        public void Dispose() => _folder.Delete(recursive: true);
    }
}
