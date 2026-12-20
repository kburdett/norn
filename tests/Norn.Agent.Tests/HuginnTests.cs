using ModelContextProtocol.Client;

namespace Norn.Agent.Tests;

/// <summary>Huginn's pipe: sessions, stopping and starting.</summary>
public sealed class HuginnTests
{
    [Fact]
    public async Task ServesSeveralSessionsAtOnce()
    {
        await using HuginnSession session = await HuginnSession.StartAsync();
        await using McpClient second = await HuginnSession.ConnectAsync(session.PipeName);
        Assert.Equal("norn", second.ServerInfo?.Name);
        Assert.Equal(["taxes"], HuginnSession.Uids(await session.ResultAsync("search_tasks", """{"view":"overdue"}""")));
        Assert.NotEmpty(await second.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StopsListeningWhenStoppedAndStartsAgain()
    {
        await using HuginnSession session = await HuginnSession.StartAsync();
        session.Huginn.Stop();
        Assert.False(session.Huginn.IsRunning);
        await Assert.ThrowsAsync<TimeoutException>(() => HuginnSession.ConnectAsync(session.PipeName, timeoutMs: 300));

        session.Huginn.Start();
        await using McpClient again = await HuginnSession.ConnectAsync(session.PipeName);
        Assert.NotEmpty(await again.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void NamesOnePipePerDatabase()
    {
        string a = HuginnPipe.NameFor(Path.Combine(Path.GetTempPath(), "a", "pim.db"));
        Assert.Equal(a, HuginnPipe.NameFor(Path.Combine(Path.GetTempPath(), "A", "PIM.db")));
        Assert.NotEqual(a, HuginnPipe.NameFor(Path.Combine(Path.GetTempPath(), "b", "pim.db")));
        Assert.StartsWith("Norn-Huginn-", a, StringComparison.Ordinal);
        Assert.Equal("Norn-Huginn-".Length + 32, a.Length);
    }
}
