using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Presentation;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Refreshes the registered workspace's durable catalog independently of windows and peer availability.</summary>
/// <remarks>2026-11-25: Fetch approved host changes and retry unconfirmed acknowledgements for FR-RECORDS-001#ac-notify.</remarks>
/// <remarks>2026-11-25: Resume durable playlist publication after a verified refresh for FR-RECORDS-001#ac-offline.</remarks>
/// <remarks>2026-11-27: Publish whether the refresh confirmed live catalog access for FR-LIBRARY-001#ac-offline.</remarks>
internal sealed class DesktopReplicaRefresh(IRequestDispatcher dispatcher, Guid library, Guid origin, ReplicaViewModel? projection,
    Func<RequestContext, CancellationToken, Task> replayPlaylists, Func<bool, Task> observeCatalogRefresh, ILogger logger)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(30);
    private CancellationTokenSource? lifetime;
    private Task? running;

    /// <summary>Starts a single automatic refresh loop for the current registration.</summary>
    internal void Start()
    {
        if (lifetime is not null)
            return;
        lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        running = DesktopFaults.ObserveBackgroundAsync(() => RunAsync(token), logger, token);
    }

    /// <summary>Joins the loop before releasing the registered desktop's local store.</summary>
    internal async Task StopAsync()
    {
        if (lifetime is not { } active)
            return;
        try
        {
            await active.CancelAsync().ConfigureAwait(false);
            await running!.ConfigureAwait(false);
        }
        finally
        {
            active.Dispose();
            lifetime = null;
            running = null;
        }
    }

    /// <summary>Polls the registered feed and reports whether the desktop can refresh its cached catalog.</summary>
    /// <remarks>2026-11-27: A snapshot-required result can come entirely from LiteDB. Only a verified non-snapshot refresh confirms live catalog access for FR-LIBRARY-001#ac-offline.</remarks>
    private async Task RunAsync(CancellationToken token)
    {
        var delay = Interval;
        ReplicationState? presented = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var context = new CommandContext(new(Guid.NewGuid(), origin), Guid.NewGuid());
                var refreshed = await dispatcher.SendAsync(new RefreshReplication(library, origin), context, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && refreshed is not Outcome<ReplicationState>.Cancelled)
                    await observeCatalogRefresh(refreshed is Outcome<ReplicationState>.Success { Value.SnapshotRequired: false }).ConfigureAwait(false);
                if (refreshed is Outcome<ReplicationState>.Success { Value: var updated })
                {
                    delay = Interval;
                    if (!updated.SnapshotRequired)
                        await replayPlaylists(context.Request, token).ConfigureAwait(false);
                    if (projection is not null && !SameState(updated, presented))
                    {
                        await projection.ReceiveAsync(updated).ConfigureAwait(false);
                        presented = updated;
                    }
                }
                else
                {
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaximumRetryDelay.Ticks));
                }
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>Suppresses identical observations over arrays reconstructed from the local store.</summary>
    /// <remarks>2026-11-27: Keep SCR45 updates tied to changed pending edits and conflicts for FR-RECORDS-001#ac-notify and ac-offline.</remarks>
    private static bool SameState(ReplicationState incoming, ReplicationState? previous) => previous is not null &&
        incoming with { Conflicts = previous.Conflicts, PendingEdits = previous.PendingEdits } == previous &&
        incoming.Conflicts.SequenceEqual(previous.Conflicts) && incoming.PendingEdits.SequenceEqual(previous.PendingEdits);
}
