using System.Collections.Concurrent;
using System.Globalization;
using Norn.App.Services;

namespace Norn.App.Tests;

/// <summary>
/// A UI thread without a window: one thread, which <c>await</c> comes back to, with timers on the
/// test's clock. An exception that would be reported to the user fails the test instead.
/// </summary>
internal sealed class TestUiThread : SynchronizationContext, IUiThread, IDisposable
{
    private readonly BlockingCollection<Action> _queue = [];
    private readonly ConcurrentQueue<Exception> _errors = new();
    private readonly TimeProvider _clock;
    private readonly Thread _thread;

    public TestUiThread(TimeProvider clock)
    {
        _clock = clock;
        _thread = new Thread(() =>
        {
            SetSynchronizationContext(this);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            foreach (Action action in _queue.GetConsumingEnumerable()) action();
        })
        { IsBackground = true, Name = "Test UI" };
        _thread.Start();
    }

    /// <summary>Runs a test's body on this thread.</summary>
    public async Task RunAsync(Func<Task> body)
    {
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Run(() => FinishAsync(body, done).Forget());
        await done.Task;
        Assert.Empty(_errors);
    }

    private static async Task FinishAsync(Func<Task> body, TaskCompletionSource done)
    {
        try
        {
            await body();
            done.SetResult();
        }
#pragma warning disable CA1031 // Passed on to the test.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            done.SetException(ex);
        }
    }

    public bool Run(Action action)
    {
        try
        {
            _queue.Add(() => Guard(action));
            return true;
        }
        catch (InvalidOperationException)
        {
            return false; // it has ended
        }
    }

    public IUiTimer CreateTimer(Action tick) => new Timer(this, tick);

    public override void Post(SendOrPostCallback d, object? state) => Run(() => d(state));

    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

    public override SynchronizationContext CreateCopy() => this;

    /// <summary>Ends the thread, once it has done what's queued.</summary>
    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join();
        _queue.Dispose();
    }

    private void Guard(Action action)
    {
        try
        {
            action();
        }
#pragma warning disable CA1031 // Fails the test, at its end.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _errors.Enqueue(ex);
        }
    }

    private sealed class Timer(TestUiThread ui, Action tick) : IUiTimer
    {
        private ITimer? _timer;
        private int _started; // a tick already queued when the timer is changed doesn't count

        public void Start(TimeSpan after)
        {
            Cancel();
            int started = _started;
            _timer = ui._clock.CreateTimer(_ => ui.Run(() =>
            {
                if (started == _started) tick();
            }), null, after, Timeout.InfiniteTimeSpan);
        }

        public void Cancel()
        {
            _started++;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
