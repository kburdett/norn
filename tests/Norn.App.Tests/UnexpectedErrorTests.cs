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
}
