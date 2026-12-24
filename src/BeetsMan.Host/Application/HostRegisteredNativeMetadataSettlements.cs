using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

internal sealed record RegisteredMetadataMapping(Guid Stable, long NativeKey, string Identity, long Revision);
internal sealed record RegisteredMetadataHostAnchor(ReadRegisteredNativeMetadataSettlement Query, Guid StableEntityId, NativeEntityKind Kind,
    string SourceProof, RegisteredNativeMetadataEdition Previous, bool HasPublishedPrevious, RegisteredMetadataMapping? Owner,
    IReadOnlyDictionary<long, RegisteredMetadataMapping> Albums, Guid? HostConflictId = null, string? HostOwningApprovalDigest = null,
    NativeMutationReadback? HostHeldObservation = null, RegisteredNativeMetadataEdition? CurrentHostPublication = null,
    RegisteredNativeMetadataLineage? Lineage = null);
internal sealed record PreparedRegisteredMetadataHostSettlement(RegisteredMetadataHostAnchor Anchor, NativeApprovedOperation? Apply,
    RegisteredNativeMetadataSettlementReceipt? Receipt);

internal interface IHostRegisteredNativeMetadataSettlementStore
{
    Task<HostOutcome<RegisteredMetadataHostAnchor>> ReadMetadataAnchorAsync(ReadRegisteredNativeMetadataSettlement query,
        AuthenticatedHostInstance caller, CancellationToken token);
    Task<HostOutcome<PreparedRegisteredMetadataHostSettlement?>> ReadMetadataSettlementAsync(ResolveRegisteredNativeMetadataSettlement request,
        AuthenticatedHostInstance caller, CancellationToken token);
    Task<HostOutcome<PreparedRegisteredMetadataHostSettlement>> PrepareMetadataSettlementAsync(ResolveRegisteredNativeMetadataSettlement request,
        AuthenticatedHostInstance caller, RegisteredNativeMetadataEdition observed, NativeApprovedOperation? approval, CancellationToken token);
    Task<HostOutcome<RegisteredNativeMetadataSettlementReceipt>> CommitMetadataSettlementAsync(ResolveRegisteredNativeMetadataSettlement request,
        AuthenticatedHostInstance caller, RegisteredNativeMetadataEdition observed, NativeApplyVerification? verified, CancellationToken token);
}

/// <summary>Coordinates fresh stock observations, exact native writes, and durable Host settlement receipts.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps ambiguous worker absence held and reuses its original approved operation.</remarks>
internal sealed class HostRegisteredNativeMetadataSettlements(Guid library, NativeLibraryLocations locations, INativeLibraryWorker worker,
    IHostRegisteredNativeMetadataSettlementStore repository)
{
    internal async Task<HostOutcome<RegisteredNativeMetadataHostReview>> ReviewAsync(AuthenticatedHostInstance caller,
        ReadRegisteredNativeMetadataSettlement query, CancellationToken token)
    {
        var source = await repository.ReadMetadataAnchorAsync(query, caller, token).ConfigureAwait(false);
        if (source is not HostOutcome<RegisteredMetadataHostAnchor>.Success { Value: var anchor })
            return source.PropagateFailure<RegisteredNativeMetadataHostReview>();
        var read = await ObserveAsync(anchor, token).ConfigureAwait(false);
        return read is HostOutcome<RegisteredNativeMetadataEdition>.Success { Value: var edition }
            ? new HostOutcome<RegisteredNativeMetadataHostReview>.Success(new(query.Access, query.Original, anchor.StableEntityId, anchor.Kind,
                query.Position, query.OriginalApprovalDigest, anchor.SourceProof, edition, anchor.HostConflictId, anchor.HostOwningApprovalDigest, anchor.Lineage))
            : read.PropagateFailure<RegisteredNativeMetadataHostReview>();
    }

    internal async Task<HostOutcome<RegisteredNativeMetadataSettlementReceipt>> ResolveAsync(AuthenticatedHostInstance caller,
        ResolveRegisteredNativeMetadataSettlement request, CancellationToken token)
    {
        if (!RegisteredNativeMetadataSettlementProtocol.IsRequest(request))
            return new HostOutcome<RegisteredNativeMetadataSettlementReceipt>.Rejected("registered-native-metadata-settlement-invalid");
        var known = await repository.ReadMetadataSettlementAsync(request, caller, token).ConfigureAwait(false);
        if (known is not HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Success { Value: var prepared })
            return known.PropagateFailure<RegisteredNativeMetadataSettlementReceipt>();
        if (prepared?.Receipt is { } prior)
            return new HostOutcome<RegisteredNativeMetadataSettlementReceipt>.Success(prior);
        if (prepared is null)
        {
            var query = Query(request);
            var source = await repository.ReadMetadataAnchorAsync(query, caller, token).ConfigureAwait(false);
            if (source is not HostOutcome<RegisteredMetadataHostAnchor>.Success { Value: var anchor })
                return source.PropagateFailure<RegisteredNativeMetadataSettlementReceipt>();
            var observed = await ObserveAsync(anchor, token).ConfigureAwait(false);
            if (observed is not HostOutcome<RegisteredNativeMetadataEdition>.Success { Value: var current })
                return observed.PropagateFailure<RegisteredNativeMetadataSettlementReceipt>();
            var pinned = await PrepareAsync(request, caller, anchor, current, token).ConfigureAwait(false);
            if (pinned is not HostOutcome<PreparedRegisteredMetadataHostSettlement>.Success { Value: var accepted })
                return pinned.PropagateFailure<RegisteredNativeMetadataSettlementReceipt>();
            prepared = accepted;
        }
        if (prepared.Receipt is { } completed)
            return new HostOutcome<RegisteredNativeMetadataSettlementReceipt>.Success(completed);
        if (prepared.Apply is not { } approval)
        {
            var observed = await ObserveAsync(prepared.Anchor, token).ConfigureAwait(false);
            return observed is HostOutcome<RegisteredNativeMetadataEdition>.Success { Value: var current } && request.Review.Host.Matches(current)
                ? await repository.CommitMetadataSettlementAsync(request, caller, current, verified: null, token).ConfigureAwait(false) :
                Changed<RegisteredNativeMetadataSettlementReceipt>();
        }

        var result = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadOutcome, locations, approval), token).ConfigureAwait(false);
        if (result.Status == NativeWorkerStatus.Pending)
        {
            var fence = await repository.ReadMetadataSettlementAsync(request, caller, token).ConfigureAwait(false);
            if (fence is not HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Success { Value.Apply: { } same } ||
                same.ApprovedIntentDigest != approval.ApprovedIntentDigest)
                return Changed<RegisteredNativeMetadataSettlementReceipt>();
            var observed = await ObserveAsync(prepared.Anchor, token).ConfigureAwait(false);
            if (observed is not HostOutcome<RegisteredNativeMetadataEdition>.Success { Value: var current } || !request.Review.Host.Matches(current))
                return Changed<RegisteredNativeMetadataSettlementReceipt>();
            result = await worker.ExecuteAsync(new(NativeWorkerOperation.Apply, locations, approval), token).ConfigureAwait(false);
        }
        if (result is not { Status: NativeWorkerStatus.Success, Mutation: { } readback })
            return result.Status is NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict
                ? new HostOutcome<RegisteredNativeMetadataSettlementReceipt>.Rejected(result.Code ?? "registered-native-metadata-settlement-held", Conflict: true)
                : new HostOutcome<RegisteredNativeMetadataSettlementReceipt>.Unavailable(result.Code ?? "registered-native-metadata-settlement-proof-unavailable");
        var proof = new NativeApplyVerification(approval.Intent.Key, approval.ApprovedIntentDigest, readback);
        return await repository.CommitMetadataSettlementAsync(request, caller, request.Review.Host, proof, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<HostOutcome<PreparedRegisteredMetadataHostSettlement>> PrepareAsync(ResolveRegisteredNativeMetadataSettlement request,
        AuthenticatedHostInstance caller, RegisteredMetadataHostAnchor anchor, RegisteredNativeMetadataEdition observed, CancellationToken token)
    {
        var review = request.Review;
        if (!review.Host.Matches(observed) || anchor.SourceProof != request.HostSourceProofDigest)
            return Changed<PreparedRegisteredMetadataHostSettlement>();
        NativeApprovedOperation? approval = null;
        if (request.Choice == RegisteredNativeAppConflictChoice.KeepLocal && !observed.SameValue(review.Desktop))
        {
            var album = review.Desktop.StableAlbumId is { } stable ? anchor.Albums.Values.SingleOrDefault(item => item.Stable == stable) : null;
            if (album is not null)
            {
                var current = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token).ConfigureAwait(false);
                if (current is not { Status: NativeWorkerStatus.Success, Inspection: { } catalog } ||
                    !catalog.Albums.Any(item => item.NativeKey == album.NativeKey && item.IdentityDigest == album.Identity))
                    return Changed<PreparedRegisteredMetadataHostSettlement>();
            }
            var key = new NativeReplicaOperationKey(library, review.Access.Enrollment.AgreementId, caller.InstanceId, request.ResolutionOperationId);
            if (RegisteredNativeMetadataSettlementProtocol.MakeIntent(key, library, review.StableEntityId, review.Kind,
                    observed, review.Desktop, album?.NativeKey) is not { } intent)
                return Changed<PreparedRegisteredMetadataHostSettlement>();
            approval = new(intent, NativeApprovalDigest.Compute(intent));
        }
        return await repository.PrepareMetadataSettlementAsync(request, caller, observed, approval, token).ConfigureAwait(false);
    }

    private async Task<HostOutcome<RegisteredNativeMetadataEdition>> ObserveAsync(RegisteredMetadataHostAnchor anchor, CancellationToken token)
    {
        var inspected = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token).ConfigureAwait(false);
        if (inspected is not { Status: NativeWorkerStatus.Success, Inspection: { Capabilities.ReadCatalog: true } operations })
            return new HostOutcome<RegisteredNativeMetadataEdition>.Unavailable("registered-native-metadata-owner-inspection-unavailable");
        var records = anchor.Kind == NativeEntityKind.Item ? operations.Items : operations.Albums;
        var owner = anchor.Owner;
        var row = owner is null ? null : records.SingleOrDefault(value => value.NativeKey == owner.NativeKey);
        if (row is not null && row.IdentityDigest != owner!.Identity)
            return Changed<RegisteredNativeMetadataEdition>();
        var album = row?.AlbumNativeKey is { } albumKey ? anchor.Albums.GetValueOrDefault(albumKey) : null;
        if (row?.AlbumNativeKey is not null && (album is null || !operations.Albums.Any(value => value.NativeKey == album.NativeKey &&
                value.IdentityDigest == album.Identity)))
            return Changed<RegisteredNativeMetadataEdition>();
        if (anchor.HostHeldObservation is { } held && (held.WasRemoved != (row is null) ||
            (held.Record is not null && (row is null || RegisteredNativeMetadataSettlementProtocol.Digest(held.Record) !=
                RegisteredNativeMetadataSettlementProtocol.Digest(row)))))
            return Changed<RegisteredNativeMetadataEdition>();
        var edition = new RegisteredNativeMetadataEdition(owner?.Revision ?? 0, owner?.NativeKey, owner?.Identity, album?.Stable, row);
        return anchor.CurrentHostPublication is { } currentlyPublished && !currentlyPublished.Matches(edition)
            ? Changed<RegisteredNativeMetadataEdition>() : new HostOutcome<RegisteredNativeMetadataEdition>.Success(edition);
    }

    internal static ReadRegisteredNativeMetadataSettlement Query(ResolveRegisteredNativeMetadataSettlement request) =>
        new(request.Review.Access, request.Review.Location, request.Review.Original,
            request.Review.AuthorPosition ?? request.Review.HostPosition ?? 0, request.Review.OriginalApprovalDigest, request.Author);

    private static HostOutcome<T> Changed<T>() => new HostOutcome<T>.Rejected("registered-native-metadata-settlement-version-changed", Conflict: true);
}
