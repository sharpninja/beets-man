using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Reconciles authenticated native metadata on the local owning catalog and its admitted author cursor.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation uses the actual Desktop outbox, beets worker, apply journal and recipient receipt.</remarks>
internal sealed class DirectNativeMetadataReconciler(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker)
{
    private readonly SemaphoreSlim receiveLane = new(1, 1);

    /// <summary>Reads immutable outbound progress for the exact active recipient and baseline.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment restricts author data to authenticated current peers.</remarks>
    internal Task<Outcome<long>> ReadOutboundHeadAsync(DirectNativeEditScope scope, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedRecipient, CancellationToken token) => store.ReadDirectNativeEditHeadAsync(scope, local, authenticatedRecipient, token);

    /// <summary>Loads one exact authored position for the authenticated recipient.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation returns the untouched approval and independent owning readback.</remarks>
    internal Task<Outcome<DirectNativeEditFrame?>> ReadOutboundAsync(DirectNativeEditPull pull, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedRecipient, CancellationToken token) => store.ReadDirectNativeEditOutboundAsync(pull, local, authenticatedRecipient, token);

    /// <summary>Records the exact recipient's durable acceptance of an original immutable position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves agreement and operation placement on replay.</remarks>
    internal Task<Outcome<bool>> AcknowledgeOutboundAsync(DirectNativeEditAck acknowledgment, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedRecipient, CancellationToken token) => store.AcknowledgeDirectNativeEditOutboundAsync(acknowledgment, local, authenticatedRecipient, token);

    /// <summary>Checks the author-owned distinct supersession before resuming the next original position.</summary>
    internal Task<Outcome<bool>> VerifyAuthorSupersessionAsync(DirectNativeSupersession proof, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedRecipient, CancellationToken token) =>
        store.VerifyDirectAuthorSupersessionAsync(proof, local, authenticatedRecipient, token);

    /// <summary>Reads the actual receiving cursor of the approved baseline and authenticated author.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume uses the target's retained per-origin metadata progress.</remarks>
    internal Task<Outcome<long>> ReadInboundPositionAsync(DirectNativeEditScope scope, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token) => store.ReadDirectNativeEditInboundPositionAsync(scope, local, authenticatedAuthor, token);

    /// <summary>Restores the confirmed native metadata peers and their established identities after a restart.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment exposes only active, admitted scopes to the transport poller.</remarks>
    internal Task<Outcome<IReadOnlyList<DirectNativeEditPeerWork>>> ReadPendingScopesAsync(DirectPeerPublicIdentity local, CancellationToken token) =>
        store.ReadPendingDirectNativeEditScopesAsync(local, token);

    /// <summary>Reads the current receiver cursor and original last-operation receipt for reconnect.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation resends a lost ACK without applying the owned metadata again.</remarks>
    internal Task<Outcome<DirectNativeEditReceiveProgress>> ReadInboundProgressAsync(DirectNativeEditScope scope, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token) =>
        store.ReadDirectNativeEditInboundProgressAsync(scope, local, authenticatedAuthor, token);

    /// <summary>Reads an exact earlier acknowledgment when the peer requests replay of a particular operation position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume does not synthesize an acknowledgment from a baseline checkpoint.</remarks>
    internal Task<Outcome<DirectNativeEditAck?>> ReadInboundAcknowledgmentAsync(DirectNativeEditScope scope, long position, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token) =>
        store.ReadDirectNativeEditInboundAcknowledgmentAsync(scope, position, local, authenticatedAuthor, token);

    /// <summary>Resumes the exact next prepared frame using only the remembered local identity and its current approved peer.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation recovers before discovery or transport polling.</remarks>
    internal async Task ResumePreparedInboundAsync(DirectNativeEditPeerWork work, DirectPeerPublicIdentity local, CancellationToken token)
    {
        var retained = await store.ReadPreparedDirectNativeEditFrameAsync(work.Inbound, local, work.Peer, token).ConfigureAwait(false);
        if (retained is Outcome<DirectNativeEditFrame?>.Success { Value: { } frame })
            await ApplyInboundAsync(frame, local, work.Peer, token).ConfigureAwait(false);
    }

    /// <summary>Reopens a previous outcome or applies one exact recipient operation with independent owner readback.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation resumes the prepared native marker without replaying an accepted physical effect.</remarks>
    internal async Task<Outcome<DirectNativeEditAck>> ApplyInboundAsync(DirectNativeEditFrame frame, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token)
    {
        try { await receiveLane.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new Outcome<DirectNativeEditAck>.Cancelled(); }
        try
        {
            var result = await store.ReadDirectNativeEditAdmissionAsync(frame, local, authenticatedAuthor, token).ConfigureAwait(false);
            if (result is not Outcome<DirectNativeEditAdmission>.Success { Value: var admission })
                return Failed<DirectNativeEditAdmission>(result);
            if (admission.Receipt is { } receipt)
                return new Outcome<DirectNativeEditAck>.Success(receipt);
            if (admission.Journal is { State: NativeApplyState.Conflict })
                return new Outcome<DirectNativeEditAck>.Conflict("direct-native-edit-conflict-held", admission.Position);

            var locations = new NativeLibraryLocations(admission.Binding.ConfigPath, admission.Binding.CatalogPath, admission.Binding.MusicRoot);
            var approval = admission.Journal?.Approval;
            if (approval is null)
            {
                var prepared = await PrepareAsync(frame, admission, locations, local, authenticatedAuthor, token).ConfigureAwait(false);
                if (prepared is not Outcome<NativeApplyRecord>.Success { Value: var pinned })
                    return Failed<NativeApplyRecord>(prepared);
                if (pinned.State == NativeApplyState.Conflict)
                    return new Outcome<DirectNativeEditAck>.Conflict("direct-native-edit-conflict-held", admission.Position);
                if (pinned.State == NativeApplyState.Applied)
                {
                    var latest = await store.ReadDirectNativeEditAdmissionAsync(frame, local, authenticatedAuthor, token).ConfigureAwait(false);
                    return latest is Outcome<DirectNativeEditAdmission>.Success { Value.Receipt: { } written }
                        ? new Outcome<DirectNativeEditAck>.Success(written) : new Outcome<DirectNativeEditAck>.Conflict("direct-native-edit-existing-receipt-mismatch", admission.Position);
                }
                approval = pinned.Approval;
            }

            var observed = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadOutcome, locations, approval), token).ConfigureAwait(false);
            if (observed.Status == NativeWorkerStatus.Pending)
            {
                var authority = await store.ReadDirectNativeEditAdmissionAsync(frame, local, authenticatedAuthor, token).ConfigureAwait(false);
                if (authority is not Outcome<DirectNativeEditAdmission>.Success { Value: var current })
                    return Failed<DirectNativeEditAdmission>(authority);
                if (current.Receipt is { } alreadyAccepted)
                    return new Outcome<DirectNativeEditAck>.Success(alreadyAccepted);
                if (current.Journal is not { State: NativeApplyState.Prepared } stillPrepared || stillPrepared.Approval.ApprovedIntentDigest != approval.ApprovedIntentDigest)
                    return new Outcome<DirectNativeEditAck>.Conflict("direct-native-edit-approval-changed", current.Position);
                if (!StillOwnsPreparedMapping(approval.Intent, current))
                    return await HoldConflictAsync(frame, approval, current, locations, local, authenticatedAuthor, token).ConfigureAwait(false);
                observed = await worker.ExecuteAsync(new(NativeWorkerOperation.Apply, locations, approval), token).ConfigureAwait(false);
            }
            if (observed.Status is NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict)
                return await HoldConflictAsync(frame, approval, admission, locations, local, authenticatedAuthor, token).ConfigureAwait(false);
            if (observed is not { Status: NativeWorkerStatus.Success, Mutation: { } readback })
                return new Outcome<DirectNativeEditAck>.DependencyFailure(observed.Code ?? "direct-native-edit-owner-readback-unavailable",
                    observed.Status is NativeWorkerStatus.Unavailable or NativeWorkerStatus.Pending);

            var verified = new NativeApplyVerification(approval.Intent.Key, approval.ApprovedIntentDigest, readback);
            var committed = await store.CommitDirectNativeEditAsync(frame, verified, local, authenticatedAuthor, CancellationToken.None).ConfigureAwait(false);
            return committed is Outcome<DirectNativeEditAck>.Conflict { Code: "native-apply-owner-revision-changed" or "native-apply-owner-key-conflict" }
                ? await HoldConflictAsync(frame, approval, admission, locations, local, authenticatedAuthor, CancellationToken.None).ConfigureAwait(false) : committed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new Outcome<DirectNativeEditAck>.Cancelled(); }
        finally { receiveLane.Release(); }
    }

    /// <summary>Pins the original authored before values with only the necessary recipient identity and stock-owned timestamps substituted.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract retains complete atomic before predicates and rejects a missing scoped album or unrelated row.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove translates catalog paths without authorizing a write to the recipient's audio.</remarks>
    private async Task<Outcome<NativeApplyRecord>> PrepareAsync(DirectNativeEditFrame frame, DirectNativeEditAdmission admission,
        NativeLibraryLocations locations, DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token)
    {
        var original = frame.Delivery.Approval.Intent;
        NativeEntityRecord? observed = null;
        if (admission.Target is { } key)
        {
            var inspection = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token).ConfigureAwait(false);
            if (inspection is not { Status: NativeWorkerStatus.Success, Inspection: { } catalog })
                return new Outcome<NativeApplyRecord>.DependencyFailure(inspection.Code ?? "direct-native-edit-inspection-unavailable", true);
            observed = FindObserved(catalog, original.TargetKind, key.NativeKey);
        }
        var before = original.Before is { } approvedBefore ? Translate(approvedBefore, admission.Target, admission.BeforeAlbum, observed) : null;
        var after = frame.Delivery.Readback.Record is { } verified
            ? Translate(verified, admission.Target, admission.AcceptedAlbum, observed) : null;
        var recipient = frame.Scope;
        var operation = new NativeReplicaOperationKey(recipient.LibraryId, recipient.AgreementId, recipient.AuthorInstanceId, original.Key.OperationId);
        var intent = new NativeApplyIntent(original.Version, operation, admission.Binding.LocalCatalogId, original.TargetKind, original.StableEntityId,
            before, after, FileEffect: null, ExpectedNativeRevision: admission.Target?.LastObservedRevision,
            RegisteredSourceApprovalDigest: RegisteredNativePathTransfer.DigestForReceiver(frame.Delivery.Approval));
        return await store.PrepareDirectNativeEditAsync(frame, new(intent, NativeApprovalDigest.Compute(intent)), local, authenticatedAuthor, token).ConfigureAwait(false);
    }

    /// <summary>Records a fresh competing physical effect without pretending it belongs to the accepted operation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains the pinned approved before and after values and the observed competing owner.</remarks>
    private async Task<Outcome<DirectNativeEditAck>> HoldConflictAsync(DirectNativeEditFrame frame, NativeApprovedOperation approval,
        DirectNativeEditAdmission admission, NativeLibraryLocations locations, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token)
    {
        var current = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token).ConfigureAwait(false);
        if (current is not { Status: NativeWorkerStatus.Success, Inspection: { } catalog })
            return new Outcome<DirectNativeEditAck>.DependencyFailure(current.Code ?? "direct-native-edit-conflict-readback-unavailable", true);
        var intent = approval.Intent;
        var observed = intent.Before is { } before ? FindObserved(catalog, intent.TargetKind, before.NativeKey) : FindCompetingCreate(catalog, intent.Accepted!);
        if (observed is null && intent.Before is null)
            return new Outcome<DirectNativeEditAck>.Conflict("direct-native-edit-conflict-readback-unavailable", admission.Position);
        var readback = new NativeMutationReadback(observed?.NativeKey ?? intent.Before!.NativeKey, intent.TargetKind, observed, observed is null);
        var conflict = new NativeApplyConflict(intent.Key, Guid.NewGuid(), approval.ApprovedIntentDigest, null, readback, null,
            intent.ExpectedNativeRevision, admission.Target?.LastObservedRevision);
        var retained = await store.HoldDirectNativeEditConflictAsync(frame, conflict, local, authenticatedAuthor, token).ConfigureAwait(false);
        return retained is Outcome<NativeApplyRecord>.Success ? new Outcome<DirectNativeEditAck>.Conflict("direct-native-edit-conflict-held", admission.Position) : Failed<NativeApplyRecord>(retained);
    }

    /// <summary>Substitutes only native-local identity, Album mapping, and owner-specific timestamps.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract compares the full authored editable values in the actual recipient-owned write transaction.</remarks>
    private static NativeEntityRecord Translate(NativeEntityRecord record, NativeEntityKey? item, NativeEntityKey? album, NativeEntityRecord? observed) =>
        NativeMetadataReplicaValues.Translate(record, item?.NativeKey, item?.NativeIdentityDigest, album?.NativeKey, observed);

    /// <summary>Checks the target and independent Album mappings again before the physical compare-and-write.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract refuses a prepared operation after its recipient's app-owned revision or binding moved.</remarks>
    private static bool StillOwnsPreparedMapping(NativeApplyIntent intent, DirectNativeEditAdmission admission) =>
        intent.Before?.NativeKey == admission.Target?.NativeKey && intent.ExpectedNativeRevision == admission.Target?.LastObservedRevision &&
        string.Equals(intent.Before?.IdentityDigest, admission.Target?.NativeIdentityDigest, StringComparison.OrdinalIgnoreCase) &&
        intent.Before?.AlbumNativeKey == admission.BeforeAlbum?.NativeKey && intent.Accepted?.AlbumNativeKey == admission.AcceptedAlbum?.NativeKey;

    private static NativeEntityRecord? FindObserved(NativeCatalogInspection catalog, NativeEntityKind kind, long key) =>
        NativeRecords(catalog, kind).SingleOrDefault(record => record.NativeKey == key);

    /// <summary>Identifies a competing creation only when its independently observed native destination is unique.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation avoids inventing ownership where multiple live candidates exist.</remarks>
    private static NativeEntityRecord? FindCompetingCreate(NativeCatalogInspection catalog, NativeEntityRecord accepted)
    {
        var candidates = NativeRecords(catalog, accepted.Kind).Where(record => accepted.Kind == NativeEntityKind.Album
            ? string.Equals(record.Album, accepted.Album, StringComparison.OrdinalIgnoreCase) && string.Equals(record.AlbumArtist, accepted.AlbumArtist, StringComparison.OrdinalIgnoreCase)
            : accepted.RelativeAudioPath is not null && string.Equals(record.RelativeAudioPath, accepted.RelativeAudioPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static NativeEntityRecord[] NativeRecords(NativeCatalogInspection catalog, NativeEntityKind kind) =>
        kind == NativeEntityKind.Album ? catalog.Albums : catalog.Items;

    private static Outcome<DirectNativeEditAck> Failed<T>(Outcome<T> outcome) => outcome switch
    {
        Outcome<T>.Invalid invalid => new Outcome<DirectNativeEditAck>.Invalid(invalid.Issues),
        Outcome<T>.Conflict conflict => new Outcome<DirectNativeEditAck>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<T>.DependencyFailure failure => new Outcome<DirectNativeEditAck>.DependencyFailure(failure.Code, failure.Retryable),
        Outcome<T>.Cancelled => new Outcome<DirectNativeEditAck>.Cancelled(),
        _ => throw new InvalidOperationException("A failed Direct native metadata result was expected.")
    };
}

/// <summary>Describes one authenticated peer and both directions of a confirmed native metadata feed.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation resumes from each author cursor without conflating it with the baseline capture position.</remarks>
internal sealed record DirectNativeEditPeerWork(DirectPeerPublicIdentity Peer, DirectNativeEditScope Inbound, DirectNativeEditScope Outbound,
    long StartingPosition, long ThroughPosition);
