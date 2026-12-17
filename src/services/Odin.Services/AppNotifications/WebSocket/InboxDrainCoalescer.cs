using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Odin.Services.AppNotifications.WebSocket;

#nullable enable

/// <summary>
/// The inbox drains each <c>InboxItemReceived</c> starts, per drive on this node: one pass at a time, and one more after
/// it for every arrival heard while it runs.
/// </summary>
/// <remarks>
/// An arrival heard during a pass may have landed after that pass last read the inbox, so it waits for the next pass,
/// which starts after it was heard.  All the arrivals heard during one pass share that next pass, so a burst costs about
/// two passes, and no call waits for more than the pass running when it came and its own.
/// </remarks>
public sealed class InboxDrainCoalescer
{
    // A drive being drained, and the pass asked for after the running one, if any
    private sealed class Draining
    {
        public TaskCompletionSource? Next;
    }

    private readonly Dictionary<Guid, Draining> _drives = new();

    /// <summary>
    /// Drains the drive now, or after the pass running.  Completes when that pass has; faults when it threw.
    /// </summary>
    /// <param name="drain">One pass.  The first caller's runs every pass, so it looks up what it needs as it runs.</param>
    public Task DrainAsync(Guid driveId, Func<Task> drain)
    {
        TaskCompletionSource pass;
        lock (_drives)
        {
            if (_drives.TryGetValue(driveId, out var draining))
            {
                return (draining.Next ??= NewPass()).Task;
            }

            _drives[driveId] = new Draining();
            pass = NewPass();
        }

        _ = RunPassesAsync(driveId, pass, drain);
        return pass.Task;
    }

    private async Task RunPassesAsync(Guid driveId, TaskCompletionSource pass, Func<Task> drain)
    {
        while (true)
        {
            try
            {
                await drain();
                pass.TrySetResult();
            }
            catch (Exception e)
            {
                pass.TrySetException(e);
            }

            // Under the lock the arrivals take, so none can ask for a pass after the last has been decided on
            lock (_drives)
            {
                var draining = _drives[driveId];
                if (draining.Next == null)
                {
                    _drives.Remove(driveId);
                    return;
                }

                pass = draining.Next;
                draining.Next = null;
            }
        }
    }

    private static TaskCompletionSource NewPass() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
