using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Services.AppNotifications.WebSocket;

namespace Odin.Services.Tests.AppNotifications;

// The drains each InboxItemReceived starts: an arrival heard while its drive's pass runs is drained by the next pass,
// and no call waits for more than the pass running when it came and its own
public class InboxDrainCoalescerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly Guid _drive = Guid.NewGuid();

    [Test]
    public async Task ArrivalsHeardDuringAPassShareOneMorePassThatTheirCallsWaitFor()
    {
        var coalescer = new InboxDrainCoalescer();
        var drain = new Passes();

        var first = coalescer.DrainAsync(_drive, drain.RunAsync);
        await drain.Started(0).WaitAsync(Timeout);
        var arrivals = Enumerable.Range(0, 5).Select(_ => coalescer.DrainAsync(_drive, drain.RunAsync)).ToList();
        drain.Finish(0);

        await drain.Started(1).WaitAsync(Timeout);
        Assert.That(arrivals.Select(a => a.Status), Has.All.EqualTo(TaskStatus.WaitingForActivation),
            "an arrival's call completed before the pass after it ran");
        drain.Finish(1);

        await Task.WhenAll(arrivals.Append(first)).WaitAsync(Timeout);
        Assert.That(drain.Count, Is.EqualTo(2), "one more pass for all the arrivals, not one each");
    }

    [Test]
    public async Task ACallDoesNotWaitForAPassAskedForAfterItsOwn()
    {
        var coalescer = new InboxDrainCoalescer();
        var drain = new Passes();

        var first = coalescer.DrainAsync(_drive, drain.RunAsync);
        await drain.Started(0).WaitAsync(Timeout);
        var arrival = coalescer.DrainAsync(_drive, drain.RunAsync);
        drain.Finish(0);

        // The first call's pass is done; the arrival's is running and held
        await first.WaitAsync(Timeout);
        await drain.Started(1).WaitAsync(Timeout);
        var later = coalescer.DrainAsync(_drive, drain.RunAsync);
        drain.Finish(1);

        // The arrival's pass is done; the later one's is running and held
        await arrival.WaitAsync(Timeout);
        Assert.That(later.Status, Is.EqualTo(TaskStatus.WaitingForActivation));
        drain.Finish(2);
        await later.WaitAsync(Timeout);
        Assert.That(drain.Count, Is.EqualTo(3));
    }

    [Test]
    public async Task APassWithNoArrivalIsTheLastAndTheNextCallStartsANewOne()
    {
        var coalescer = new InboxDrainCoalescer();
        var drain = new Passes(open: true);

        await coalescer.DrainAsync(_drive, drain.RunAsync).WaitAsync(Timeout);
        Assert.That(drain.Count, Is.EqualTo(1));

        await coalescer.DrainAsync(_drive, drain.RunAsync).WaitAsync(Timeout);
        Assert.That(drain.Count, Is.EqualTo(2));
    }

    [Test]
    public async Task EachDriveDrainsOnItsOwn()
    {
        var coalescer = new InboxDrainCoalescer();
        var held = new Passes();
        var other = new Passes(open: true);

        var first = coalescer.DrainAsync(_drive, held.RunAsync);
        await held.Started(0).WaitAsync(Timeout);

        await coalescer.DrainAsync(Guid.NewGuid(), other.RunAsync).WaitAsync(Timeout);
        Assert.That(other.Count, Is.EqualTo(1));

        held.Finish(0);
        await first.WaitAsync(Timeout);
    }

    [Test]
    public async Task APassThatThrowsFaultsOnlyItsOwnCallsAndTheNextPassRuns()
    {
        var coalescer = new InboxDrainCoalescer();
        var drain = new Passes(throwOnPass: 0);

        var first = coalescer.DrainAsync(_drive, drain.RunAsync);
        await drain.Started(0).WaitAsync(Timeout);
        var arrival = coalescer.DrainAsync(_drive, drain.RunAsync);
        drain.Finish(0);

        Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(Timeout));
        await drain.Started(1).WaitAsync(Timeout);
        drain.Finish(1);
        await arrival.WaitAsync(Timeout);

        Assert.That(drain.Count, Is.EqualTo(2));
    }

    // Counts its passes; pass n waits until Finish(n), unless all are open
    private sealed class Passes(bool open = false, int? throwOnPass = null)
    {
        private readonly List<(TaskCompletionSource started, TaskCompletionSource finish)> _passes = [];
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public Task Started(int n) => Pass(n).started.Task;

        public void Finish(int n) => Pass(n).finish.TrySetResult();

        public async Task RunAsync()
        {
            var n = Interlocked.Increment(ref _count) - 1;
            var (started, finish) = Pass(n);
            started.TrySetResult();
            if (!open)
            {
                await finish.Task;
            }

            if (n == throwOnPass)
            {
                throw new InvalidOperationException("pass failed");
            }
        }

        private (TaskCompletionSource started, TaskCompletionSource finish) Pass(int n)
        {
            lock (_passes)
            {
                while (_passes.Count <= n)
                {
                    _passes.Add((new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
                }

                return _passes[n];
            }
        }
    }
}
