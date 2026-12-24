using System.IO.Pipes;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Norn.Mcp;

namespace Norn.Agent.Tests;

/// <summary>norn-mcp's part: carrying messages between an agent's stdio and Norn's pipe.</summary>
public sealed class RelayTests : IAsyncLifetime
{
    private static readonly TimeSpan s_failAfter = TimeSpan.FromSeconds(30);

    private readonly RelayClock _clock = new();

    // The agent's ends of norn-mcp's stdin and stdout, and norn-mcp's own.
    private readonly AnonymousPipeServerStream _agentWrites = new(PipeDirection.Out);
    private readonly AnonymousPipeServerStream _agentReads = new(PipeDirection.In);
    private readonly AnonymousPipeClientStream _stdin;
    private readonly AnonymousPipeClientStream _stdout;
    private readonly NamedPipeServerStream _norn;
    private readonly NamedPipeClientStream _pipe;

    public RelayTests()
    {
        _stdin = new AnonymousPipeClientStream(PipeDirection.In, _agentWrites.ClientSafePipeHandle);
        _stdout = new AnonymousPipeClientStream(PipeDirection.Out, _agentReads.ClientSafePipeHandle);
        string name = "norn-test-" + Guid.NewGuid().ToString("N");
        _norn = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
    }

    /// <summary>Says when the relay starts waiting for late replies: the only time it needs a clock.</summary>
    private sealed class RelayClock : FakeTimeProvider
    {
        private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Waiting => _waiting.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ITimer timer = base.CreateTimer(callback, state, dueTime, period);
            _waiting.TrySetResult();
            return timer;
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await Task.WhenAll(_norn.WaitForConnectionAsync(Token), _pipe.ConnectAsync(Token));

    public async ValueTask DisposeAsync()
    {
        // The writing ends first: a read still waiting on the other end finishes with them.
        await _agentWrites.DisposeAsync();
        await _stdout.DisposeAsync();
        await _pipe.DisposeAsync();
        await _norn.DisposeAsync();
        await _stdin.DisposeAsync();
        await _agentReads.DisposeAsync();
    }

    private static async Task SendAsync(Stream to, string message) => await to.WriteAsync(Encoding.UTF8.GetBytes(message), Token);

    private static async Task<string> ReceiveAsync(Stream from, int length)
    {
        byte[] buffer = new byte[length];
        await from.ReadExactlyAsync(buffer, Token).AsTask().WaitAsync(s_failAfter, Token);
        return Encoding.UTF8.GetString(buffer);
    }

    [Fact]
    public async Task MessagesGoBothWaysAndALateReplyStillArrives()
    {
        Task relay = Relay.RunAsync(_stdin, _stdout, _pipe, _clock);
        await SendAsync(_agentWrites, "first?");
        Assert.Equal("first?", await ReceiveAsync(_norn, 6));
        await SendAsync(_norn, "first!");
        Assert.Equal("first!", await ReceiveAsync(_agentReads, 6));

        await SendAsync(_agentWrites, "last?");
        await _agentWrites.DisposeAsync(); // the agent is done
        Assert.Equal("last?", await ReceiveAsync(_norn, 5));
        await _clock.Waiting.WaitAsync(s_failAfter, Token);
        await SendAsync(_norn, "last!");
        Assert.Equal("last!", await ReceiveAsync(_agentReads, 5));
        Assert.False(relay.IsCompleted); // there may be more

        await _norn.DisposeAsync();
        await relay.WaitAsync(s_failAfter, Token);
    }

    [Fact]
    public async Task ItEndsWhenTheAgentLeavesThoughNornStaysConnected()
    {
        Task relay = Relay.RunAsync(_stdin, _stdout, _pipe, _clock);
        await _agentWrites.DisposeAsync();
        await _clock.Waiting.WaitAsync(s_failAfter, Token);
        _clock.Advance(Relay.Patience);
        await relay.WaitAsync(s_failAfter, Token);
        Assert.True(_norn.IsConnected);
    }

    [Fact]
    public async Task ItEndsWhenNornGoesAwayThoughTheAgentIsStillThere()
    {
        Task relay = Relay.RunAsync(_stdin, _stdout, _pipe, _clock);
        await _norn.DisposeAsync();
        await relay.WaitAsync(s_failAfter, Token);
        Assert.True(_agentWrites.IsConnected);
    }
}
