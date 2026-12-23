using System.Net;
using Norn.App.Services;
using Norn.Data;

namespace Norn.App.Tests;

/// <summary>Syncing several accounts at once.</summary>
public sealed class AccountsServiceTests : AppTestBase
{
    private const string First = "cloud.example.com";
    private const string Second = "other.example.com";

    /// <summary>Answers every request with an error, but the first server's only once the second has been asked too.</summary>
    private sealed class Servers
    {
        private readonly TaskCompletionSource _secondAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool WereAskedTogether { get; private set; }

        public HttpMessageHandler Connect() => new Handler(this);

        private sealed class Handler(Servers servers) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri!.Host == Second)
                {
                    servers._secondAsked.TrySetResult();
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
                await servers._secondAsked.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
                servers.WereAskedTogether = true;
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
        }
    }

    [Fact]
    public async Task ASlowServerDoesntHoldUpTheOtherAccounts()
    {
        long second = Store.UpsertAccount(new Uri($"https://{Second}/"), "norn", null, null).Id;
        foreach (long account in new[] { AccountId, second })
        {
            Store.SetCredentialReference(account, "test");
            Credentials.Saved[("test", "norn")] = "a-secret";
        }
        Servers servers = new();
        await using AccountsService accounts = new(Database, Credentials, Clock, servers.Connect);

        SyncSummary summary = await accounts.SyncAllAsync(Norn.Sync.SyncTrigger.Manual, TestContext.Current.CancellationToken);

        Assert.True(servers.WereAskedTogether);
        Assert.False(summary.Succeeded);
        // In the accounts' order, though the second finished first.
        Assert.Collection(summary.Errors,
            e => Assert.StartsWith($"norn@{First}: ", e, StringComparison.Ordinal),
            e => Assert.StartsWith($"norn@{Second}: ", e, StringComparison.Ordinal));
        Assert.Equal([AccountId, second], summary.AccountIds);
    }

    [Fact]
    public async Task AnAccountWithoutAPasswordDoesntStopTheOther()
    {
        long second = Store.UpsertAccount(new Uri($"https://{Second}/"), "norn", null, null).Id;
        Store.SetCredentialReference(second, "test");
        Credentials.Saved[("test", "norn")] = "a-secret";
        await using AccountsService accounts = new(Database, Credentials, Clock, new Servers().Connect);

        SyncSummary summary = await accounts.SyncAllAsync(Norn.Sync.SyncTrigger.Manual, TestContext.Current.CancellationToken);

        SignInProblem problem = Assert.Single(summary.SignIn);
        Assert.Equal((AccountId, true), (problem.AccountId, problem.MissingPassword));
        Assert.Equal(2, summary.Errors.Count);
        Assert.Contains("503", summary.Errors[1], StringComparison.Ordinal);
    }
}
