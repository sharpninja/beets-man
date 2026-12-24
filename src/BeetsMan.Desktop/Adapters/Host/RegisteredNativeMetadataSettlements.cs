using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Connects exact Registered native metadata decisions to the Desktop and Host owning lanes.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation only the reviewed edition, original position and independent owning evidence can complete the decision.</remarks>
internal sealed partial class RegisteredNativeMetadataSettlements(Guid library, Guid origin, LiteDbDesktopPlaylistStore store,
    HttpRegisteredNativeEditsHost host, INativeLibraryWorker worker, Func<RegisteredNativeEditAuthority, bool> selected)
    : IRegisteredNativeMetadataSettlementOwner
{
    /// <inheritdoc />
    public async Task<Outcome<RegisteredNativeMetadataSettlementReview>> ReviewMetadataSettlementAsync(
        ReviewRegisteredNativeMetadataSettlement request, CancellationToken token)
    {
        var read = await ReadAuthorityAsync(token).ConfigureAwait(false);
        return read is Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner }
            ? await ReviewAsync(owner, request, token).ConfigureAwait(false)
            : Failure<RegisteredNativeEditAuthority, RegisteredNativeMetadataSettlementReview>(read);
    }

    /// <inheritdoc />
    public async Task<Outcome<RegisteredNativeMetadataSettlementResult>> SettleMetadataAsync(SettleRegisteredNativeMetadataConflict request,
        Guid operation, CancellationToken token)
    {
        var read = await ReadAuthorityAsync(token).ConfigureAwait(false);
        if (read is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return Failure<RegisteredNativeEditAuthority, RegisteredNativeMetadataSettlementResult>(read);
        var review = request.Review.Token;
        if (review.Access != owner.Access || review.RecipientInstanceId != origin)
            return Changed<RegisteredNativeMetadataSettlementResult>(owner.Position);
        var prior = await store.ReadRegisteredMetadataDesktopSettlementAsync(owner, review.ConflictId, token).ConfigureAwait(false);
        if (prior is not Outcome<RegisteredMetadataDesktopWork?>.Success { Value: var pending })
            return Failure<RegisteredMetadataDesktopWork?, RegisteredNativeMetadataSettlementResult>(prior);
        if (pending is not null)
            return LiteDbDesktopPlaylistStore.SameRegisteredMetadataDesktopCommand(pending.Decision.Command, request)
                ? await CompleteAsync(pending, token).ConfigureAwait(false) : Changed<RegisteredNativeMetadataSettlementResult>(owner.Position);

        var current = await ReviewAsync(owner, new(library, origin, review.Location, review.ConflictId), token).ConfigureAwait(false);
        if (current is not Outcome<RegisteredNativeMetadataSettlementReview>.Success { Value: var repeated })
            return Failure<RegisteredNativeMetadataSettlementReview, RegisteredNativeMetadataSettlementResult>(current);
        if (!LiteDbDesktopPlaylistStore.SameRegisteredMetadataDesktopCommand(request, new(repeated, request.Choice)))
            return Changed<RegisteredNativeMetadataSettlementResult>(owner.Position);
        var observed = await ObserveAsync(owner, review.StableEntityId, review.Kind, review.Host.StableAlbumId, token).ConfigureAwait(false);
        if (observed is not Outcome<RegisteredMetadataObservation>.Success { Value: var edition })
            return Failure<RegisteredMetadataObservation, RegisteredNativeMetadataSettlementResult>(observed);
        if (!review.Desktop.Matches(edition.Edition))
            return Changed<RegisteredNativeMetadataSettlementResult>(owner.Position);
        NativeApprovedOperation? approval = null;
        if (request.Choice == RegisteredNativeAppConflictChoice.KeepHost && !edition.Edition.SameValue(review.Host))
        {
            var key = new NativeReplicaOperationKey(library, owner.Access.Enrollment.AgreementId, origin, operation);
            var intent = RegisteredNativeMetadataSettlementProtocol.MakeIntent(key, owner.Binding.LocalCatalogId, review.StableEntityId,
                review.Kind, edition.Edition, review.Host, edition.DestinationAlbumKey);
            if (intent is null)
                return Changed<RegisteredNativeMetadataSettlementResult>(owner.Position);
            approval = new(intent, NativeApprovalDigest.Compute(intent));
        }
        var prepared = await store.PrepareRegisteredMetadataDesktopSettlementAsync(owner, new(request, operation), edition.Edition, approval, token)
            .ConfigureAwait(false);
        return prepared is Outcome<RegisteredMetadataDesktopWork>.Success { Value: var ready }
            ? await CompleteAsync(ready, token).ConfigureAwait(false) : Failure<RegisteredMetadataDesktopWork, RegisteredNativeMetadataSettlementResult>(prepared);
    }

    /// <summary>Resumes an authorized decision before sending later author work or applying later Host positions.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves distinct author and Host ordering after restart.</remarks>
    internal async Task<Outcome<bool>> ResumeAsync(RegisteredNativeEditAuthority owner, CancellationToken token)
    {
        if (!selected(owner))
            return Changed<bool>(owner.Position);
        var read = await store.ReadPendingRegisteredMetadataSettlementsAsync(owner, token).ConfigureAwait(false);
        if (read is not Outcome<System.Collections.Immutable.ImmutableArray<RegisteredMetadataDesktopWork>>.Success { Value: var decisions })
            return Failure<System.Collections.Immutable.ImmutableArray<RegisteredMetadataDesktopWork>, bool>(read);
        foreach (var work in decisions)
        {
            var result = await CompleteAsync(work, token).ConfigureAwait(false);
            if (result is not Outcome<RegisteredNativeMetadataSettlementResult>.Success)
                return Failure<RegisteredNativeMetadataSettlementResult, bool>(result);
        }
        return new Outcome<bool>.Success(!decisions.IsEmpty);
    }

    /// <summary>Builds the exact choice against two independently checked and currently scoped native editions.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reopens the authentic source and rejects a changed local conflict observation.</remarks>
    private async Task<Outcome<RegisteredNativeMetadataSettlementReview>> ReviewAsync(RegisteredNativeEditAuthority owner,
        ReviewRegisteredNativeMetadataSettlement request, CancellationToken token)
    {
        ReadRegisteredNativeMetadataSettlement query;
        RegisteredNativeEditConflict? held = null;
        RegisteredNativeEditPage? inbound = null;
        if (request.Location == RegisteredNativeMetadataConflictLocation.HostAuthor)
        {
            var read = await store.ReadRegisteredNativeEditOutboundAsync(owner, token).ConfigureAwait(false);
            if (read is not Outcome<RegisteredNativeAuthorEdit?>.Success { Value: var author })
                return Failure<RegisteredNativeAuthorEdit?, RegisteredNativeMetadataSettlementReview>(read);
            if (author is null)
                return Changed<RegisteredNativeMetadataSettlementReview>(owner.Position);
            var original = author.Approval.Intent.Key with { AgreementId = owner.Access.Enrollment.AgreementId };
            query = new(owner.Access, request.Location, original, author.Position, author.Approval.ApprovedIntentDigest, author);
        }
        else if (request.Location == RegisteredNativeMetadataConflictLocation.DesktopRecipient)
        {
            var read = await host.ReadAsync(new(owner.Access, owner.Position), token).ConfigureAwait(false);
            if (read is not Outcome<RegisteredNativeEditPage>.Success { Value: var page })
                return Failure<RegisteredNativeEditPage, RegisteredNativeMetadataSettlementReview>(read);
            if (page.Native is { } original && original.Receipt.OriginInstanceId != origin)
            {
                var admission = await store.ReadRegisteredNativeInboundAsync(owner, page, token).ConfigureAwait(false);
                if (admission is not Outcome<RegisteredNativeEditAdmission>.Success { Value: { Journal: { State: NativeApplyState.Conflict } journal } })
                    return admission is Outcome<RegisteredNativeEditAdmission>.Success ? Changed<RegisteredNativeMetadataSettlementReview>(owner.Position) :
                        Failure<RegisteredNativeEditAdmission, RegisteredNativeMetadataSettlementReview>(admission);
                held = RegisteredNativeEditConflict.FromJournal(journal, page.ThroughPosition, original.Receipt.OriginalApprovalDigest);
                query = new(owner.Access, request.Location, original.HostApproval.Intent.Key with { AgreementId = owner.Access.Enrollment.AgreementId },
                    page.ThroughPosition, original.Receipt.OriginalApprovalDigest);
            }
            else if (page.MetadataSettlement is { } successor && successor.OriginInstanceId != origin)
            {
                var admission = await store.ReadRegisteredMetadataSuccessorAsync(owner, page, token).ConfigureAwait(false);
                if (admission is not Outcome<RegisteredMetadataSuccessorState>.Success { Value.Conflict: { } conflict })
                    return admission is Outcome<RegisteredMetadataSuccessorState>.Success ? Changed<RegisteredNativeMetadataSettlementReview>(owner.Position) :
                        Failure<RegisteredMetadataSuccessorState, RegisteredNativeMetadataSettlementReview>(admission);
                held = conflict;
                query = new(owner.Access, request.Location, new(library, owner.Access.Enrollment.AgreementId, successor.OriginInstanceId, successor.OperationId),
                    page.ThroughPosition, successor.RequestDigest);
            }
            else
            {
                return Changed<RegisteredNativeMetadataSettlementReview>(owner.Position);
            }
            if (held is null || held.ConflictId != request.ConflictId)
                return Changed<RegisteredNativeMetadataSettlementReview>(owner.Position);
            inbound = page;
        }
        else
        {
            return Changed<RegisteredNativeMetadataSettlementReview>(owner.Position);
        }

        var remote = await host.ReadMetadataSettlementAsync(query, token).ConfigureAwait(false);
        if (remote is not Outcome<RegisteredNativeMetadataHostReview>.Success { Value: var peer })
            return Failure<RegisteredNativeMetadataHostReview, RegisteredNativeMetadataSettlementReview>(remote);
        var local = await ObserveAsync(owner, peer.StableEntityId, peer.Kind, requiredAlbum: null, token).ConfigureAwait(false);
        if (local is not Outcome<RegisteredMetadataObservation>.Success { Value.Edition: var current })
            return Failure<RegisteredMetadataObservation, RegisteredNativeMetadataSettlementReview>(local);
        if (query.Author is { } sent && (peer.HostConflictId != request.ConflictId || peer.StableEntityId != sent.Approval.Intent.StableEntityId ||
                peer.Kind != sent.Approval.Intent.TargetKind || peer.HostOwningApprovalDigest is null ||
                current.NativeRevision != sent.AcceptedNativeRevision || !ExactObserved(current, sent.Readback) ||
                current.StableAlbumId != sent.AcceptedAlbumContextId) ||
            held is not null && (peer.SourceProofDigest != SourceDigest(inbound) ||
                held.StableEntityId != peer.StableEntityId || held.EntityKind != peer.Kind || !ExactObserved(current, held.ObservedNative) ||
                current.NativeRevision != (held.ObservedNativeRevision ?? 0)))
            return Changed<RegisteredNativeMetadataSettlementReview>(owner.Position);
        var review = new RegisteredNativeMetadataReview(owner.Access, origin, request.Location, query.Original, request.ConflictId,
            peer.StableEntityId, peer.Kind, query.Author?.Position, inbound?.ThroughPosition, query.OriginalApprovalDigest,
            held?.OwningApprovalDigest ?? peer.HostOwningApprovalDigest!,
            held is not null ? RegisteredNativeMetadataSettlementProtocol.Digest(held) : peer.SourceProofDigest, peer.Host, current, peer.Lineage);
        return RegisteredNativeMetadataSettlementProtocol.IsReview(review)
            ? new Outcome<RegisteredNativeMetadataSettlementReview>.Success(new(review, peer.SourceProofDigest, query.Author, inbound))
            : Changed<RegisteredNativeMetadataSettlementReview>(owner.Position);
    }

    /// <summary>Recovers the exact native marker, records the local proof, and optionally waits for the authenticated Host's durable result.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation never turns a failed or ambiguous Apply into a no-op observation.</remarks>
    private async Task<Outcome<RegisteredNativeMetadataSettlementResult>> CompleteAsync(RegisteredMetadataDesktopWork work, CancellationToken token)
    {
        if (work.Receipt is { } prior)
            return new Outcome<RegisteredNativeMetadataSettlementResult>.Success(prior);
        var review = work.Decision.Command.Review.Token;
        if (work.Proof is null)
        {
            NativeApplyVerification? verified = null;
            if (work.Apply is { } apply)
            {
                var locations = Locations(work.Authority);
                var result = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadOutcome, locations, apply), token).ConfigureAwait(false);
                if (result.Status == NativeWorkerStatus.Pending)
                {
                    var active = await ReadAuthorityAsync(token).ConfigureAwait(false);
                    if (active is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var current } || current != work.Authority)
                        return Changed<RegisteredNativeMetadataSettlementResult>(work.Authority.Position);
                    var ready = await ObserveAsync(current, review.StableEntityId, review.Kind, review.Host.StableAlbumId, token).ConfigureAwait(false);
                    if (ready is not Outcome<RegisteredMetadataObservation>.Success { Value: var exact } || !review.Desktop.Matches(exact.Edition) ||
                        apply.Intent.Accepted?.AlbumNativeKey != exact.DestinationAlbumKey)
                        return Changed<RegisteredNativeMetadataSettlementResult>(work.Authority.Position);
                    result = await worker.ExecuteAsync(new(NativeWorkerOperation.Apply, locations, apply), token).ConfigureAwait(false);
                }
                if (result is not { Status: NativeWorkerStatus.Success, Mutation: { } actual })
                    return result.Status is NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict
                        ? Changed<RegisteredNativeMetadataSettlementResult>(work.Authority.Position)
                        : new Outcome<RegisteredNativeMetadataSettlementResult>.DependencyFailure("registered-native-metadata-desktop-proof-unavailable", true);
                verified = new(apply.Intent.Key, apply.ApprovedIntentDigest, actual);
            }
            else
            {
                var read = await ObserveAsync(work.Authority, review.StableEntityId, review.Kind, null, token).ConfigureAwait(false);
                if (read is not Outcome<RegisteredMetadataObservation>.Success { Value.Edition: var observed } || !review.Desktop.Matches(observed))
                    return Changed<RegisteredNativeMetadataSettlementResult>(work.Authority.Position);
            }
            var retained = await store.RecordRegisteredMetadataDesktopProofAsync(work, review.Desktop, verified, CancellationToken.None).ConfigureAwait(false);
            if (retained is not Outcome<RegisteredMetadataDesktopWork>.Success { Value: var exactWork })
                return Failure<RegisteredMetadataDesktopWork, RegisteredNativeMetadataSettlementResult>(retained);
            work = exactWork;
        }

        RegisteredNativeMetadataSettlementReceipt? remote = null;
        if (review.Location != RegisteredNativeMetadataConflictLocation.DesktopRecipient || work.Decision.Command.Choice != RegisteredNativeAppConflictChoice.KeepHost)
        {
            var reply = await host.ResolveMetadataSettlementAsync(LiteDbDesktopPlaylistStore.MetadataDesktopHostRequest(work), token).ConfigureAwait(false);
            if (reply is not Outcome<RegisteredNativeMetadataSettlementReceipt>.Success { Value: var proof })
                return Failure<RegisteredNativeMetadataSettlementReceipt, RegisteredNativeMetadataSettlementResult>(reply);
            remote = proof;
        }
        var completed = await store.CommitRegisteredMetadataDesktopSettlementAsync(work, remote, CancellationToken.None).ConfigureAwait(false);
        return completed is Outcome<RegisteredMetadataDesktopWork>.Success { Value.Receipt: { } receipt }
            ? new Outcome<RegisteredNativeMetadataSettlementResult>.Success(receipt)
            : completed is Outcome<RegisteredMetadataDesktopWork>.Success
                ? new Outcome<RegisteredNativeMetadataSettlementResult>.DependencyFailure("registered-native-metadata-settlement-receipt-unavailable", true)
                : Failure<RegisteredMetadataDesktopWork, RegisteredNativeMetadataSettlementResult>(completed);
    }

    /// <summary>Reads the current catalog and independently translates only the recipient's stable Album mapping.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract rejects occupied retired keys and unverified Album identities.</remarks>
    private async Task<Outcome<RegisteredMetadataObservation>> ObserveAsync(RegisteredNativeEditAuthority owner, Guid stable, NativeEntityKind kind,
        Guid? requiredAlbum, CancellationToken token)
    {
        var mapped = await store.ReadRegisteredMetadataDesktopOwnerAsync(owner, stable, kind, token).ConfigureAwait(false);
        if (mapped is not Outcome<RegisteredMetadataDesktopOwner>.Success { Value: var exact })
            return Failure<RegisteredMetadataDesktopOwner, RegisteredMetadataObservation>(mapped);
        var inspected = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, Locations(owner)), token).ConfigureAwait(false);
        if (inspected is not { Status: NativeWorkerStatus.Success, Inspection: { Capabilities.ReadCatalog: true } catalog })
            return new Outcome<RegisteredMetadataObservation>.DependencyFailure("registered-native-metadata-owner-inspection-unavailable", true);
        var mapping = exact.Mapping;
        var records = kind == NativeEntityKind.Item ? catalog.Items : catalog.Albums;
        var row = mapping is null ? null : records.SingleOrDefault(record => record.NativeKey == mapping.NativeKey);
        if (row is not null && row.IdentityDigest != mapping!.NativeIdentityDigest)
            return Changed<RegisteredMetadataObservation>(owner.Position);
        var beforeAlbum = row?.AlbumNativeKey is { } before ? exact.Albums.SingleOrDefault(key => key.NativeKey == before) : null;
        var afterAlbum = requiredAlbum is { } after ? exact.Albums.SingleOrDefault(key => key.StableEntityId == after) : null;
        if (row?.AlbumNativeKey is not null && beforeAlbum is null || requiredAlbum is not null && afterAlbum is null ||
            beforeAlbum is not null && !catalog.Albums.Any(item => item.NativeKey == beforeAlbum.NativeKey && item.IdentityDigest == beforeAlbum.NativeIdentityDigest) ||
            afterAlbum is not null && !catalog.Albums.Any(item => item.NativeKey == afterAlbum.NativeKey && item.IdentityDigest == afterAlbum.NativeIdentityDigest))
            return Changed<RegisteredMetadataObservation>(owner.Position);
        var edition = new RegisteredNativeMetadataEdition(mapping?.LastObservedRevision ?? 0, mapping?.NativeKey, mapping?.NativeIdentityDigest,
            beforeAlbum?.StableEntityId, row);
        return RegisteredNativeMetadataSettlementProtocol.IsEdition(edition, kind)
            ? new Outcome<RegisteredMetadataObservation>.Success(new(edition, afterAlbum?.NativeKey)) : Changed<RegisteredMetadataObservation>(owner.Position);
    }

    /// <summary>Requires the active selected native catalog for both evaluation and resume.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment never routes a deactivated catalog's decision to a cached owner.</remarks>
    private async Task<Outcome<RegisteredNativeEditAuthority>> ReadAuthorityAsync(CancellationToken token)
    {
        var active = await store.ReadRegisteredNativeEditAuthorityAsync(library, origin, token).ConfigureAwait(false);
        return active is Outcome<RegisteredNativeEditAuthority?>.Success { Value: var loaded }
            ? loaded is not null && selected(loaded) ? new Outcome<RegisteredNativeEditAuthority>.Success(loaded)
                : new Outcome<RegisteredNativeEditAuthority>.DependencyFailure("registered-native-metadata-settlement-unavailable", true)
            : Failure<RegisteredNativeEditAuthority?, RegisteredNativeEditAuthority>(active);
    }

    private static NativeLibraryLocations Locations(RegisteredNativeEditAuthority owner) =>
        new(owner.Binding.ConfigPath, owner.Binding.CatalogPath, owner.Binding.MusicRoot);

    private static string? SourceDigest(RegisteredNativeEditPage? page) => page?.MetadataSettlement is { } successor
        ? RegisteredNativeMetadataSettlementProtocol.Digest(successor) : page?.Native is { } original
            ? RegisteredNativeMetadataSettlementProtocol.Digest(original) : null;

    private static bool ExactObserved(RegisteredNativeMetadataEdition edition, NativeMutationReadback heard) => heard.WasRemoved
        ? heard.Record is null && edition.Record is null && (edition.NativeKey is null || edition.NativeKey == heard.NativeKey)
        : edition.Record is { } current && heard.Record is { } before && edition.NativeKey == heard.NativeKey &&
            RegisteredNativeMetadataSettlementProtocol.Digest(current) == RegisteredNativeMetadataSettlementProtocol.Digest(before);

    private static Outcome<T> Changed<T>(long? position) => new Outcome<T>.Conflict("registered-native-metadata-settlement-version-changed", position);

    private static Outcome<TTo> Failure<TFrom, TTo>(Outcome<TFrom> failure) => failure switch
    {
        Outcome<TFrom>.Invalid invalid => new Outcome<TTo>.Invalid(invalid.Issues),
        Outcome<TFrom>.Conflict conflict => new Outcome<TTo>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TFrom>.DependencyFailure dependency => new Outcome<TTo>.DependencyFailure(dependency.Code, dependency.Retryable),
        Outcome<TFrom>.Cancelled => new Outcome<TTo>.Cancelled(),
        _ => throw new InvalidOperationException("A failed Registered metadata settlement outcome was expected.")
    };

    private sealed record RegisteredMetadataObservation(RegisteredNativeMetadataEdition Edition, long? DestinationAlbumKey);
}
