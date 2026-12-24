using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Adapters.PeerSync;

internal sealed partial class DirectPeerDesktopNetwork
{
    /// <summary>Maintains ordered native metadata exchange independently of long audio or baseline transfers.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation discovers pending current scopes and resumes from retained application receipts.</remarks>
    private async Task RunNativeEditDispatchAsync(DirectPeerIdentityLease identity, CancellationToken token)
    {
        if (nativeEdits is not { } receiver)
            return;
        using var timer = new PeriodicTimer(ControlRetryInterval, clock);
        do
        {
            var available = index.Read(true, 0);
            if (!available.IsRunning)
                continue;
            if (await receiver.ReadPendingScopesAsync(identity.Identity, token).ConfigureAwait(false) is not
                Outcome<IReadOnlyList<DirectNativeEditPeerWork>>.Success { Value: var pending })
                continue;

            foreach (var work in pending)
            {
                token.ThrowIfCancellationRequested();
                await receiver.ResumePreparedInboundAsync(work, identity.Identity, token).ConfigureAwait(false);
                if (available.Candidates.IsEmpty)
                    continue;
                if (nativeResolutions is { } resolution && await resolution.ReadPendingAsync(work.Inbound, identity.Identity, work.Peer, token)
                    .ConfigureAwait(false) is Outcome<DirectNativeLocalResolutionWork?>.Success { Value: { } approved })
                    await DeliverDataAsync(identity, work.Peer, (session, wire) => session.OfferNativeLocalResolutionAsync(approved, resolution, wire, token), token)
                        .ConfigureAwait(false);
                if (await receiver.ReadInboundProgressAsync(work.Inbound, identity.Identity, work.Peer, token).ConfigureAwait(false) is
                    Outcome<DirectNativeEditReceiveProgress>.Success { Value: var progress })
                {
                    await DeliverDataAsync(identity, work.Peer, (session, wire) => session.PullNativeEditAsync(work.Inbound,
                        progress.ThroughPosition, progress.LatestAcknowledgment, receiver, wire, token, progress.LatestSupersession), token).ConfigureAwait(false);
                }
                if (await audio.Store.ReadPendingDirectNativeAppResolutionAsync(work.Inbound, identity.Identity, work.Peer, token)
                    .ConfigureAwait(false) is Outcome<DirectNativeAppResolutionOffer?>.Success { Value: { } appChoice })
                    await DeliverDataAsync(identity, work.Peer, (session, wire) => session.OfferNativeAppResolutionAsync(appChoice, audio.Store, wire, token), token)
                        .ConfigureAwait(false);
                if (await audio.Store.ReadNativePlaylistProgressAsync(work.Inbound, identity.Identity, work.Peer, token).ConfigureAwait(false) is
                    Outcome<DirectNativePlaylistProgress>.Success { Value: var playlists })
                {
                    var poll = new DirectNativePlaylistPoll(work.Inbound, playlists.ThroughRevision, playlists.LatestAcknowledgment, playlists.LatestSupersession);
                    await DeliverDataAsync(identity, work.Peer, (session, wire) => session.PullNativePlaylistAsync(poll, audio.Store, wire, token), token)
                        .ConfigureAwait(false);
                }
                if (await audio.Store.ReadPendingDirectNativeRatingResolutionAsync(work.Inbound, identity.Identity, work.Peer, token)
                    .ConfigureAwait(false) is Outcome<DirectNativeRatingResolutionOffer?>.Success { Value: { } ratingChoice })
                    await DeliverDataAsync(identity, work.Peer, (session, wire) => session.OfferNativeRatingResolutionAsync(ratingChoice, audio.Store, wire, token), token)
                        .ConfigureAwait(false);
                if (await audio.Store.ReadDirectNativeRatingProgressAsync(work.Inbound, identity.Identity, work.Peer, token).ConfigureAwait(false) is
                    Outcome<DirectNativeRatingProgress>.Success { Value: var ratings })
                {
                    var poll = new DirectNativeRatingPoll(work.Inbound, ratings.ThroughPosition, ratings.LatestAcknowledgment, ratings.LatestSupersession);
                    await DeliverDataAsync(identity, work.Peer, (session, wire) => session.PullNativeRatingAsync(poll, audio.Store, wire, token), token)
                        .ConfigureAwait(false);
                }
            }
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }
}
