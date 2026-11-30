using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Addresses one authenticated origin's stream at a durable checkpoint and optional pinned upper bound.</summary>
/// <remarks>2026-11-29: Scope resumed data pulls for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerRecordPull(Guid AgreementId, string ScopeDigest, Guid SnapshotId, long AfterSequence, long? UpperSequence, int Limit);

/// <summary>Identifies the live peer and the exact scope requested by a record receiver.</summary>
/// <remarks>2026-11-29: Keep the route independent of authenticated origin for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerPendingRecords(DirectPeerRecordPull Pull, DirectPeerPublicIdentity Peer);

public sealed partial class DirectPeerRecordJournal
{
    /// <summary>Reads approved peer streams from their last committed receive cursors.</summary>
    public Task<Outcome<IReadOnlyList<DirectPeerPendingRecords>>> PendingReceivesAsync(DirectPeerPublicIdentity local, CancellationToken token) =>
        writes.ExecuteAsync<IReadOnlyList<DirectPeerPendingRecords>>(repository =>
        {
            List<DirectPeerPendingRecords> requests = [];
            foreach (var state in repository.List())
            {
                if (!state.IsActive || Endpoint(state, local) is not { } peer || !CanPublish(state, peer.InstanceId) ||
                    repository.ReadBaseline(state.Transcript.ProposalId) is not
                        { Stage: DirectPeerSyncStage.Incremental, PeerConfirmed: true, Manifest: { } manifest } progress)
                    continue;
                var through = progress.Checkpoints.Single(cursor => cursor.OriginId == peer.InstanceId).ReceivedThrough;
                requests.Add(new(new(state.Transcript.ProposalId, state.TermsDigest, manifest.SnapshotId, through, null, 100), peer));
            }
            return new Outcome<IReadOnlyList<DirectPeerPendingRecords>>.Success(requests);
        }, token);

    /// <summary>Rechecks the captured scope immediately before issuing another operation to an authenticated peer.</summary>
    public Task<Outcome<bool>> CanDeliverAsync(DirectPeerRecordPull pull, DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer,
        CancellationToken token) => writes.ExecuteAsync<bool>(repository => Authorized(repository, pull.AgreementId, pull.ScopeDigest, local, peer,
            local.InstanceId)?.Manifest?.SnapshotId == pull.SnapshotId ? new Outcome<bool>.Success(true) : Unavailable<bool>(), token);
}
