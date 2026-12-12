using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Odin.Services.AppNotifications.WebSocket;

/// <summary>
/// One inbox drain per drive at a time on this node, for the drains each <c>InboxItemReceived</c> starts.  An arrival
/// heard while its drive's drain runs starts none of its own: it waits for that drain, which then runs once more,
/// since the drain may have read the inbox before the arrival was in it.  However many arrive meanwhile, it runs once
/// more, not once each.
/// </summary>
public sealed class InboxDrainCoalescer
{
    private sealed class Run
    {
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Again;
    }

    private readonly Dictionary<Guid, Run> _runs = new();

    /// <summary>
    /// Runs <paramref name="drain"/> for the drive, or, while it runs already, has it run once more.  Completes when the
    /// drive's inbox was drained after this call: when the drain has run with nothing heard meanwhile.
    /// </summary>
    /// <param name="drain">Must not throw: a drain that fails would leave the arrivals waiting on it to the next one.</param>
    public Task DrainAsync(Guid driveId, Func<Task> drain)
    {
        Run run;
        lock (_runs)
        {
            if (_runs.TryGetValue(driveId, out var running))
            {
                running.Again = true;
                return running.Done.Task;
            }

            run = new Run();
            _runs[driveId] = run;
        }

        return RunAsync(driveId, run, drain);
    }

    private async Task RunAsync(Guid driveId, Run run, Func<Task> drain)
    {
        try
        {
            while (true)
            {
                await drain();

                // Removed under the same lock the arrivals take, so none can ask for another run after the last
                lock (_runs)
                {
                    if (!run.Again)
                    {
                        _runs.Remove(driveId);
                        return;
                    }

                    run.Again = false;
                }
            }
        }
        finally
        {
            // After a drain that threw anyway: its run goes, so the next arrival starts a new one
            lock (_runs)
            {
                if (_runs.TryGetValue(driveId, out var mapped) && mapped == run)
                {
                    _runs.Remove(driveId);
                }
            }

            run.Done.TrySetResult();
        }
    }
}
