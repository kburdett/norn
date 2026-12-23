using Norn.App.Services;
using Norn.App.ViewModels;

namespace Norn.App.Tests;

/// <summary>Not beside other tests: an unexpected error is shown by every main view model there is.</summary>
[CollectionDefinition(nameof(UnexpectedErrorTests), DisableParallelization = true)]
public sealed class UnexpectedErrorsAlone;

[Collection(nameof(UnexpectedErrorTests))]
public sealed class UnexpectedErrorTests : AppTestBase
{
    [Fact]
    public Task IsShownAndNornCarriesOn() => WithMainAsync(async main =>
    {
        UiErrors.Report(new NotSupportedException("a bug"));
        await UntilAsync(() => main.Toasts.Count > 0, "the error shown");
        NotificationViewModel notice = Assert.Single(main.Toasts);
        Assert.Equal((NoticeSeverity.Error, "Something went wrong"), (notice.Severity, notice.Title));
    });

    [Fact]
    public Task ATaskNobodyAwaitsReportsItsFailure() => WithMainAsync(async main =>
    {
        Task.FromException(new NotSupportedException("a bug")).Forget();
        await UntilAsync(() => main.Toasts.Count > 0, "the error shown");
    });

    [Fact]
    public void GoesToTheLogAndNotStraightToTheDisk()
    {
        string bug = NewBug();
        AppLog.Start(verbose: false);
        UiErrors.Report(new NotSupportedException(bug));
        AppLog.Stop();

        Assert.Contains(bug, Logged(), StringComparison.Ordinal);
        Assert.DoesNotContain(bug, CrashLogged(), StringComparison.Ordinal);
    }

    [Fact]
    public void OneThatEndsNornIsInBothLogs()
    {
        string bug = NewBug();
        AppLog.Start(verbose: false);
        UiErrors.ReportFatal(new NotSupportedException(bug));

        Assert.False(AppLog.IsRunning);
        Assert.Contains(bug, Logged(), StringComparison.Ordinal);
        Assert.Contains(bug, CrashLogged(), StringComparison.Ordinal);
    }

    [Fact]
    public void OneAfterLoggingStoppedStillGoesToTheCrashLog()
    {
        string bug = NewBug();
        AppLog.Start(verbose: false);
        AppLog.Stop();
        UiErrors.Report(new NotSupportedException(bug));

        Assert.Contains(bug, CrashLogged(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheCrashLogStartsAgainOnceItsBig()
    {
        Directory.CreateDirectory(AppPaths.LogFolder);
        File.WriteAllText(AppPaths.CrashLog, new string('x', 1024 * 1024 + 1));
        string bug = NewBug();
        AppPaths.WriteCrashLog(new NotSupportedException(bug));

        Assert.Contains(bug, CrashLogged(), StringComparison.Ordinal);
        Assert.DoesNotContain("xxx", CrashLogged(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStepThatFailsIsReportedAndTheNextStillRuns()
    {
        List<Exception> reported = [];
        void OnReported(object? sender, Exception e) => reported.Add(e);
        UiErrors.Reported += OnReported;
        try
        {
            await UiErrors.GuardAsync(() => throw new NotSupportedException("at once"));
            await UiErrors.GuardAsync(() => Task.FromException(new NotSupportedException("later")));
        }
        finally
        {
            UiErrors.Reported -= OnReported;
        }
        Assert.Equal(["at once", "later"], reported.Select(e => e.Message));
    }

    private static string NewBug() => "bug " + Guid.NewGuid().ToString("N");

    private static string Logged() => string.Concat(Directory.GetFiles(AppPaths.LogFolder, "norn-*.log").Select(File.ReadAllText));

    private static string CrashLogged() => File.Exists(AppPaths.CrashLog) ? File.ReadAllText(AppPaths.CrashLog) : "";
}
