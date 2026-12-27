using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Norn.App.Services;

namespace Norn.App.Tests;

/// <summary>
/// One Norn per database. Two threads stand in for two copies of Norn, as a mutex belongs to a
/// thread: nothing here depends on the path of the program, which is the point.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SingleInstanceTests
{
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(30);

    private readonly string _database = Path.Combine(Path.GetTempPath(), "norn-tests", Guid.NewGuid().ToString("N"), "pim.db");

    public SingleInstanceTests() =>
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Norn's lock is Windows' own, and Norn only runs there.");

    /// <summary>Another copy of Norn that has the database, until disposed (or ended without letting go).</summary>
    private sealed class OtherNorn : IDisposable
    {
        private readonly ManualResetEventSlim _done = new();
        private readonly Thread _thread;

        public OtherNorn(string database, bool letsGo = true)
        {
            using ManualResetEventSlim ready = new();
            bool held = false;
            _thread = new Thread(() =>
            {
#pragma warning disable CA2000 // Not disposed when it stands for a Norn that crashed.
                SingleInstance instance = new(database);
#pragma warning restore CA2000
                held = instance.TryHold();
                ready.Set();
                _done.Wait();
                if (letsGo) instance.Dispose();
            });
            _thread.Start();
            ready.Wait();
            Assert.True(held);
        }

        public void Dispose()
        {
            _done.Set();
            _thread.Join();
            _done.Dispose();
        }
    }

    [Fact]
    public void TheFirstHasTheDatabaseAndASecondDoesnt()
    {
        using OtherNorn other = new(_database);
        using SingleInstance second = new(_database);
        Assert.False(second.TryHold());
    }

    [Fact]
    public void ThePathsCaseAndFormDontMatter()
    {
        using OtherNorn other = new(_database);
        string folder = Path.GetDirectoryName(_database)!;
        using SingleInstance second = new(Path.Combine(folder, "logs", "..", "PIM.DB"));
        Assert.False(second.TryHold());
    }

    [Fact]
    public void AnotherDatabaseHasItsOwnNorn()
    {
        using OtherNorn other = new(_database);
        using SingleInstance second = new(_database + "2");
        Assert.True(second.TryHold());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // it crashed
    public void TheDatabaseIsFreeOnceItsNornHasEnded(bool letsGo)
    {
        using (new OtherNorn(_database, letsGo))
        {
        }
        using SingleInstance next = new(_database);
        Assert.Equal(LaunchResult.First, next.Claim(LaunchRequest.Show, TimeSpan.Zero));
    }

    [Fact]
    public void ASecondLaunchHandsItsRequestOver()
    {
        using OtherNorn other = new(_database);
        using BlockingCollection<LaunchRequest> received = [];
        using IDisposable listening = SingleInstance.Listen(_database, received.Add);
        using SingleInstance second = new(_database);
        foreach (LaunchRequest request in new[] { LaunchRequest.Show, LaunchRequest.Background, LaunchRequest.Quit, LaunchRequest.Show })
        {
            Assert.Equal(LaunchResult.HandedOver, second.Claim(request, s_patience));
            Assert.True(received.TryTake(out LaunchRequest got, s_patience));
            Assert.Equal(request, got);
        }
    }

    [Fact]
    public void OneThatDoesntAnswerIsUnreachable()
    {
        using OtherNorn other = new(_database);
        using (SingleInstance.Listen(_database, _ => Assert.Fail("It had stopped listening.")))
        {
        }
        using SingleInstance second = new(_database);
        Assert.Equal(LaunchResult.Unreachable, second.Claim(LaunchRequest.Show, TimeSpan.FromMilliseconds(200)));
        Assert.False(second.TryHold());
    }

    [Fact]
    public async Task ALaunchWaitsForANornThatsStillStarting()
    {
        using OtherNorn other = new(_database);
        Task<LaunchResult> second = Task.Run(() =>
        {
            using SingleInstance instance = new(_database);
            return instance.Claim(LaunchRequest.Show, s_patience);
        }, TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        using BlockingCollection<LaunchRequest> received = [];
        using IDisposable listening = SingleInstance.Listen(_database, received.Add);
        Assert.Equal(LaunchResult.HandedOver, await second);
        Assert.True(received.TryTake(out LaunchRequest got, s_patience));
        Assert.Equal(LaunchRequest.Show, got);
    }

    [Fact]
    public async Task ALaunchWaitsForANornThatsQuittingThenStarts()
    {
        Task<LaunchResult> second;
        using (new OtherNorn(_database))
        {
            second = Task.Run(() =>
            {
                using SingleInstance instance = new(_database);
                return instance.Claim(LaunchRequest.Show, s_patience);
            }, TestContext.Current.CancellationToken);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(second.IsCompleted);
        }
        Assert.Equal(LaunchResult.First, await second);
    }
}
