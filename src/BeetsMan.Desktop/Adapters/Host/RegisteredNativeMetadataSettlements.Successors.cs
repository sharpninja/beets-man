using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

internal sealed partial class RegisteredNativeMetadataSettlements
{
    /// <summary>Consumes one typed, authenticated winning native edition using the receiving catalog's actual owner.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps an exact own echo separate from a competing foreign result.</remarks>
    internal async Task<Outcome<ReplicationState>> ApplySuccessorAsync(RegisteredNativeEditAuthority owner, RegisteredNativeEditPage page,
        CancellationToken token)
    {
        var source = page.MetadataSettlement!;
        if (source.OriginInstanceId == origin)
            return await store.CommitRegisteredMetadataSuccessorAsync(owner, page, null, null, token).ConfigureAwait(false);
        var fetched = await store.ReadRegisteredMetadataSuccessorAsync(owner, page, token).ConfigureAwait(false);
        if (fetched is not Outcome<RegisteredMetadataSuccessorState>.Success { Value: var state })
            return Failure<RegisteredMetadataSuccessorState, ReplicationState>(fetched);
        if (state.Conflict is not null)
            return Changed<ReplicationState>(owner.Position);
        var approval = state.Journal?.Approval;
        if (approval is null)
        {
            var read = await ObserveAsync(owner, source.StableEntityId, source.Kind, source.Accepted.StableAlbumId, token).ConfigureAwait(false);
            if (read is not Outcome<RegisteredMetadataObservation>.Success { Value: var observed })
                return Failure<RegisteredMetadataObservation, ReplicationState>(read);
            if (!observed.Edition.SameValue(source.Previous))
                return await store.HoldRegisteredMetadataSuccessorAsync(owner, page, observed.Edition, token).ConfigureAwait(false);
            if (observed.Edition.SameValue(source.Accepted))
                return await store.CommitRegisteredMetadataSuccessorAsync(owner, page, observed.Edition, null, token).ConfigureAwait(false);
            var key = new NativeReplicaOperationKey(source.LibraryId, owner.Access.Enrollment.AgreementId, source.OriginInstanceId, source.OperationId);
            var proposed = RegisteredNativeMetadataSettlementProtocol.MakeIntent(key, owner.Binding.LocalCatalogId, source.StableEntityId,
                source.Kind, observed.Edition, source.Accepted, observed.DestinationAlbumKey);
            if (proposed is null)
                return await store.HoldRegisteredMetadataSuccessorAsync(owner, page, observed.Edition, token).ConfigureAwait(false);
            var prepared = await store.PrepareRegisteredMetadataSuccessorAsync(owner, page, observed.Edition,
                new(proposed, NativeApprovalDigest.Compute(proposed)), token).ConfigureAwait(false);
            if (prepared is not Outcome<RegisteredMetadataSuccessorState>.Success { Value.Journal.Approval: { } expected })
                return prepared is Outcome<RegisteredMetadataSuccessorState>.Success ? Changed<ReplicationState>(owner.Position) :
                    Failure<RegisteredMetadataSuccessorState, ReplicationState>(prepared);
            approval = expected;
        }
        var locations = Locations(owner);
        var result = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadOutcome, locations, approval), token).ConfigureAwait(false);
        if (result.Status == NativeWorkerStatus.Pending)
        {
            var active = await store.ReadRegisteredMetadataSuccessorAsync(owner, page, token).ConfigureAwait(false);
            if (active is not Outcome<RegisteredMetadataSuccessorState>.Success { Value: { Conflict: null, Journal.Approval: { } expected } } ||
                expected.ApprovedIntentDigest != approval.ApprovedIntentDigest)
                return Changed<ReplicationState>(owner.Position);
            result = await worker.ExecuteAsync(new(NativeWorkerOperation.Apply, locations, approval), token).ConfigureAwait(false);
        }
        if (result is { Status: NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict })
        {
            var read = await ObserveAsync(owner, source.StableEntityId, source.Kind, null, token).ConfigureAwait(false);
            return read is Outcome<RegisteredMetadataObservation>.Success { Value.Edition: var actual }
                ? await store.HoldRegisteredMetadataSuccessorAsync(owner, page, actual, token).ConfigureAwait(false)
                : Failure<RegisteredMetadataObservation, ReplicationState>(read);
        }
        return result is { Status: NativeWorkerStatus.Success, Mutation: { } verified }
            ? await store.CommitRegisteredMetadataSuccessorAsync(owner, page, null, new(approval.Intent.Key, approval.ApprovedIntentDigest, verified),
                CancellationToken.None).ConfigureAwait(false)
            : new Outcome<ReplicationState>.DependencyFailure("registered-native-metadata-successor-proof-unavailable", true);
    }
}
