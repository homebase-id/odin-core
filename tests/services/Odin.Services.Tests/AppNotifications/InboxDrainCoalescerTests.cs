using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Services.AppNotifications.WebSocket;

namespace Odin.Services.Tests.AppNotifications;

// The drains each InboxItemReceived starts: an arrival heard while its drive's drain runs must be drained too, by that
// drain running once more
public class InboxDrainCoalescerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly Guid _drive = Guid.NewGuid();

    [Test]
    public async Task AnArrivalHeardDuringADrainIsDrainedByOneMoreRunBeforeItsCallCompletes()
    {
        var coalescer = new InboxDrainCoalescer();
        var drain = new GatedDrain();

        var first = coalescer.DrainAsync(_drive, drain.RunAsync);
        await drain.Started.WaitAsync(Timeout);
        var arrival = coalescer.DrainAsync(_drive, drain.RunAsync);
        drain.Open();

        await arrival.WaitAsync(Timeout);
        Assert.That(drain.Runs, Is.EqualTo(2), "the arrival's call completed without a run after it was heard");
        await first.WaitAsync(Timeout);
        Assert.That(drain.Runs, Is.EqualTo(2));
    }

    [Test]
    public async Task ManyArrivalsHeardDuringADrainMakeOneMoreRunNotOneEach()
    {
        var coalescer = new InboxDrainCoalescer();
        var drain = new GatedDrain();

        var first = coalescer.DrainAsync(_drive, drain.RunAsync);
        await drain.Started.WaitAsync(Timeout);
        var arrivals = Enumerable.Range(0, 5).Select(_ => coalescer.DrainAsync(_drive, drain.RunAsync)).ToList();
        drain.Open();

        await Task.WhenAll(arrivals.Append(first)).WaitAsync(Timeout);
        Assert.That(drain.Runs, Is.EqualTo(2));
    }

    [Test]
    public async Task ADrainWithNoArrivalRunsOnceAndTheNextArrivalStartsANewOne()
    {
        var coalescer = new InboxDrainCoalescer();
        var drain = new GatedDrain();
        drain.Open();

        await coalescer.DrainAsync(_drive, drain.RunAsync).WaitAsync(Timeout);
        Assert.That(drain.Runs, Is.EqualTo(1));

        await coalescer.DrainAsync(_drive, drain.RunAsync).WaitAsync(Timeout);
        Assert.That(drain.Runs, Is.EqualTo(2));
    }

    [Test]
    public async Task EachDriveDrainsOnItsOwn()
    {
        var coalescer = new InboxDrainCoalescer();
        var blocked = new GatedDrain();
        var other = new GatedDrain();
        other.Open();

        var first = coalescer.DrainAsync(_drive, blocked.RunAsync);
        await blocked.Started.WaitAsync(Timeout);

        await coalescer.DrainAsync(Guid.NewGuid(), other.RunAsync).WaitAsync(Timeout);
        Assert.That(other.Runs, Is.EqualTo(1));

        blocked.Open();
        await first.WaitAsync(Timeout);
        Assert.That(blocked.Runs, Is.EqualTo(1));
    }

    [Test]
    public async Task ADrainThatThrowsReleasesItsWaitersAndTheDrive()
    {
        var coalescer = new InboxDrainCoalescer();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = coalescer.DrainAsync(_drive, async () =>
        {
            started.TrySetResult();
            await gate.Task;
            throw new InvalidOperationException("drain failed");
        });
        await started.Task.WaitAsync(Timeout);
        var arrival = coalescer.DrainAsync(_drive, () => Task.CompletedTask);
        gate.SetResult();

        Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(Timeout));
        await arrival.WaitAsync(Timeout);

        var drain = new GatedDrain();
        drain.Open();
        await coalescer.DrainAsync(_drive, drain.RunAsync).WaitAsync(Timeout);
        Assert.That(drain.Runs, Is.EqualTo(1), "the drive stayed held by the drain that threw");
    }

    // Counts its runs; each waits until opened, and the first tells it started
    private sealed class GatedDrain
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);
        public Task Started => _started.Task;

        public void Open() => _open.TrySetResult();

        public async Task RunAsync()
        {
            Interlocked.Increment(ref _runs);
            _started.TrySetResult();
            await _open.Task;
        }
    }
}
