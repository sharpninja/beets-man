using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Retains the owning local identity and journal state for one current authenticated feed position.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract keeps distinct author provenance and local native preconditions through recovery.</remarks>
internal sealed record RegisteredNativeEditAdmission(RegisteredNativeEditAuthority Authority, NativeEntityKey? Target,
    NativeEntityKey? BeforeAlbum, NativeEntityKey? AcceptedAlbum, NativeApplyRecord? Journal);

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RegisteredNativeEditCommand = "RegisteredNativeEdit";

    /// <summary>Rechecks the current baseline and original Host publication before resuming a local owning apply.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps each prepared cursor fixed until verified local readback.</remarks>
    internal Task<Outcome<RegisteredNativeEditAdmission>> ReadRegisteredNativeInboundAsync(RegisteredNativeEditAuthority authority,
        RegisteredNativeEditPage page, CancellationToken token) => OnLaneAsync(() => ReadRegisteredNativeInbound(authority, page), token);

    /// <summary>Pins the original incoming proof and the exact recipient operation together before the local worker can write.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps prepared journal and source placement under one Desktop transaction.</remarks>
    internal Task<Outcome<NativeApplyRecord>> PrepareRegisteredNativeInboundAsync(RegisteredNativeEditAuthority requested,
        RegisteredNativeEditPage page, NativeApprovedOperation approval, CancellationToken token) =>
        OnLaneAsync(() => Transact(() =>
        {
            var scope = ReadRegisteredNativeInbound(requested, page);
            if (scope is not Outcome<RegisteredNativeEditAdmission>.Success { Value: var admission })
                return NativeBaselineFailure<RegisteredNativeEditAdmission, NativeApplyRecord>(scope);
            if (admission.Journal is { } prior)
                return prior.Approval.ApprovedIntentDigest == approval.ApprovedIntentDigest ? new Outcome<NativeApplyRecord>.Success(prior) :
                    new Outcome<NativeApplyRecord>.Conflict("registered-native-edit-recipient-approval-changed", admission.Authority.Position);

            var source = page.Native!.HostApproval.Intent;
            var proposed = approval.Intent;
            if (proposed.Key != RegisteredInboundOperation(requested, page) || proposed.LocalCatalogId != admission.Authority.Binding.LocalCatalogId ||
                proposed.TargetKind != source.TargetKind || proposed.StableEntityId != source.StableEntityId ||
                !RegisteredNativePathTransfer.MatchesDestination(page.Native.Author.Approval, proposed) ||
                proposed.ExpectedNativeRevision != admission.Target?.LastObservedRevision || proposed.Before?.NativeKey != admission.Target?.NativeKey ||
                proposed.Before?.AlbumNativeKey != admission.BeforeAlbum?.NativeKey || proposed.Accepted is { } accepted &&
                (accepted.NativeKey != (admission.Target?.NativeKey ?? 0) || accepted.AlbumNativeKey != admission.AcceptedAlbum?.NativeKey) ||
                !NativeMetadataReplicaValues.SameEditableValues(source.Before, proposed.Before) ||
                !NativeMetadataReplicaValues.SameEditableValues(page.Native.HostReadback.Record, proposed.Accepted))
                return new Outcome<NativeApplyRecord>.Conflict("registered-native-edit-recipient-approval-changed", admission.Authority.Position);

            var journal = new NativeApplyJournalStorage(database).Prepare(approval, MatchesDesktopNativeApplyOwner);
            if (journal.Failure != NativeJournalFailure.None)
                return NativeJournalOutcome(journal);
            var key = proposed.Key;
            PendingRecords().Insert(new BsonDocument
            {
                ["_id"] = RegisteredInboundOperationId(key), ["CommandType"] = RegisteredNativeEditCommand, ["State"] = "Admitted",
                ["LibraryId"] = key.LibraryId, ["AgreementId"] = key.AgreementId, ["OriginInstanceId"] = key.OriginInstanceId, ["OperationId"] = key.OperationId,
                ["IntentDigest"] = approval.ApprovedIntentDigest, ["Payload"] = new BsonDocument
                {
                    ["Version"] = 1, ["SnapshotId"] = requested.Access.SnapshotId, ["RecipientInstanceId"] = requested.Recipient,
                    ["HostPosition"] = page.ThroughPosition, ["PublicationDigest"] = RegisteredNativePublicationDigest(page.Native),
                    ["OriginalApprovalDigest"] = page.Native.Receipt.OriginalApprovalDigest,
                    [NativeInboundRecoveryEnvelope.Column] = NativeInboundRecoveryEnvelope.Write(page,
                        RegisteredNativeEditJson.Default.RegisteredNativeEditPage, admission.Authority.Binding)
                }
            });
            return NativeJournalOutcome(journal);
        }, token), token);

    /// <summary>Commits verified local mapping, original receipt and global Host cursor atomically.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation leaves cursor and acknowledgments untouched until every owning change is durable.</remarks>
    internal Task<Outcome<ReplicationState>> CommitRegisteredNativeInboundAsync(RegisteredNativeEditAuthority authority,
        RegisteredNativeEditPage page, NativeApplyVerification verified, CancellationToken token) =>
        OnLaneAsync(() => Transact<ReplicationState>(() =>
        {
            var scope = ReadRegisteredNativeInbound(authority, page);
            if (scope is not Outcome<RegisteredNativeEditAdmission>.Success { Value: var admission })
                return NativeBaselineFailure<RegisteredNativeEditAdmission, ReplicationState>(scope);
            if (admission.Journal is not { State: NativeApplyState.Prepared or NativeApplyState.Applied } pinned || pinned.Approval.Intent.Key != verified.Operation ||
                pinned.Approval.ApprovedIntentDigest != verified.ApprovedIntentDigest)
                return new Outcome<ReplicationState>.Conflict("registered-native-edit-recipient-approval-unavailable", admission.Authority.Position);

            var operations = PendingRecords();
            var prior = operations.FindById(RegisteredInboundOperationId(verified.Operation));
            var checkpoint = RegisteredInboundCheckpoint(authority, page);
            var result = new NativeApplyJournalStorage(database).Commit(verified, checkpoint, (intent, _) =>
            {
                if (CommitDesktopNativeApplyEffects(intent, verified.Mutation, checkpoint) is { } failure)
                    return failure;
                if (page.Native is { Author.ImportMedia: { } media } publication && publication.Receipt.OriginInstanceId != authority.Recipient)
                {
                    if (RecordNativeImportAudioGeneration(admission.Authority.Binding, intent, media, RegisteredImportAudio, page.ThroughPosition) is { } mediaFailure)
                        return mediaFailure;
                    if (!RecordRegisteredEditMediaReceive(admission.Authority, publication))
                        return "registered-edit-media-recipient-work-not-recorded";
                }
                prior["State"] = "Accepted";
                return operations.Update(prior) ? null : "registered-native-edit-recipient-receipt-write-failed";
            });
            if (result.Failure != NativeJournalFailure.None)
                return NativeBaselineFailure<NativeApplyRecord, ReplicationState>(NativeJournalOutcome(result));
            var closed = FinishPlaylistRecipientLineage(admission.Authority, page);
            return closed is Outcome<bool>.Success ? ReadReplicaState(page.LibraryId, authority.Recipient, CatalogCheckpoint(page.LibraryId)) :
                NativeBaselineFailure<bool, ReplicationState>(closed);
        }, token), token);

    /// <summary>Holds a proved competing local effect without emitting or forwarding a new operation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps the pending approval and full observed competing state for review.</remarks>
    internal Task<Outcome<NativeApplyRecord>> HoldRegisteredNativeInboundAsync(RegisteredNativeEditAuthority authority,
        RegisteredNativeEditPage page, NativeApplyConflict conflict, CancellationToken token) =>
        OnLaneAsync(() => Transact(() =>
        {
            var scope = ReadRegisteredNativeInbound(authority, page);
            if (scope is not Outcome<RegisteredNativeEditAdmission>.Success { Value: var admission })
                return NativeBaselineFailure<RegisteredNativeEditAdmission, NativeApplyRecord>(scope);
            if (admission.Journal is not { State: NativeApplyState.Prepared or NativeApplyState.Conflict } saved ||
                saved.Approval.Intent.Key != conflict.Operation || saved.Approval.ApprovedIntentDigest != conflict.ApprovedIntentDigest)
                return new Outcome<NativeApplyRecord>.Conflict("registered-native-edit-recipient-approval-unavailable", admission.Authority.Position);
            return NativeJournalOutcome(new NativeApplyJournalStorage(database).HoldConflict(conflict));
        }, token), token);

    /// <summary>Applies an ordinary Host position or accepts an exact echo of a locally owned operation without rewriting native values.</summary>
    /// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate and FR-LIBRARYREPLICA-001#ac-durable-reconciliation share one ordered cursor and one existing owner.</remarks>
    internal Task<Outcome<ReplicationState>> AdvanceRegisteredNativePositionAsync(RegisteredNativeEditAuthority authority,
        RegisteredNativeEditPage page, CancellationToken token) =>
        OnLaneAsync(() => Transact<ReplicationState>(() =>
        {
            var scoped = CheckRegisteredNativeEditAuthority(authority);
            if (scoped is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var current })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, ReplicationState>(scoped);
            if (!RegisteredNativeEditWire.IsPage(current.Access, current.Recipient, current.Position, page))
                return new Outcome<ReplicationState>.Conflict("registered-native-edit-feed-position-changed", current.Position);
            var checkpoint = CatalogCheckpoint(page.LibraryId);
            if (page.Native is { } echo)
            {
                if (echo.Receipt.OriginInstanceId != current.Recipient)
                    return new Outcome<ReplicationState>.Conflict("registered-native-edit-recipient-effect-required", current.Position);
                var saved = AcknowledgeRegisteredNativeEdit(current, echo.Author, echo.Receipt, token);
                if (saved is not Outcome<bool>.Success)
                    return NativeBaselineFailure<bool, ReplicationState>(saved);
            }
            if (page.Ordinary is { } ordinary)
            {
                var guarded = GuardRegisteredOrdinaryPlaylists(current, ordinary);
                if (guarded is not Outcome<RegisteredOrdinaryPlaylistGuard>.Success { Value: var guard })
                    return NativeBaselineFailure<RegisteredOrdinaryPlaylistGuard, ReplicationState>(guarded);
                if (guard.Held)
                    return ReadReplicaState(page.LibraryId, current.Recipient, checkpoint);
                var guardedListeners = GuardRegisteredOrdinaryListeners(current, ordinary);
                if (guardedListeners is not Outcome<RegisteredOrdinaryListenerGuard>.Success { Value: var listenerGuard })
                    return NativeBaselineFailure<RegisteredOrdinaryListenerGuard, ReplicationState>(guardedListeners);
                if (listenerGuard.Held)
                    return ReadReplicaState(page.LibraryId, current.Recipient, checkpoint);
                var retained = RecordOrdinaryPlaylistRecipientLineage(current, ordinary);
                if (retained is not Outcome<System.Collections.Immutable.ImmutableHashSet<Guid>>.Success { Value: var protectedPlaylists })
                    return NativeBaselineFailure<System.Collections.Immutable.ImmutableHashSet<Guid>, ReplicationState>(retained);
                foreach (var effect in ordinary.Changes)
                {
                    token.ThrowIfCancellationRequested();
                    if (effect.Kind == CatalogEntityKind.Playlist && (guard.Ignored.Contains(effect.RecordId) || protectedPlaylists.Contains(effect.RecordId)) ||
                        effect.Kind == CatalogEntityKind.Favorite && listenerGuard.IgnoredFavorites.Contains(effect.RecordId))
                        continue;
                    if (!ApplyCatalogChange(page.LibraryId, ordinary.Revision, effect))
                        return new Outcome<ReplicationState>.Conflict("catalog-record-scope-conflict", current.Position);
                }
            }
            if (page.Rating is { } rating)
            {
                var applied = ApplyRegisteredNativeRatingPublication(current, rating);
                if (applied is not Outcome<bool>.Success { Value: var accepted })
                    return NativeBaselineFailure<bool, ReplicationState>(applied);
                if (!accepted)
                    return ReadReplicaState(page.LibraryId, current.Recipient, checkpoint);
            }
            if (page.RatingResolution is { } resolvedRating)
            {
                var applied = ApplyRegisteredRatingResolutionPublication(current, resolvedRating);
                if (applied is not Outcome<bool>.Success { Value: var accepted })
                    return NativeBaselineFailure<bool, ReplicationState>(applied);
                if (!accepted)
                    return ReadReplicaState(page.LibraryId, current.Recipient, checkpoint);
            }
            if (page.Listener is { } listener)
            {
                var applied = ApplyRegisteredNativeListenerPublication(current, listener);
                if (applied is not Outcome<bool>.Success { Value: var accepted })
                    return NativeBaselineFailure<bool, ReplicationState>(applied);
                if (!accepted)
                    return ReadReplicaState(page.LibraryId, current.Recipient, checkpoint);
            }
            if (page.Playlist is { } playlist)
            {
                var applied = ApplyRegisteredNativePlaylistPublication(current, playlist);
                if (applied is not Outcome<bool>.Success { Value: var accepted })
                    return NativeBaselineFailure<bool, ReplicationState>(applied);
                if (!accepted)
                    return ReadReplicaState(page.LibraryId, current.Recipient, checkpoint);
            }
            if (page.PlaylistRecipientSettlement is { } resolvedPlaylist)
            {
                var applied = ApplyRegisteredPlaylistRecipientPublication(current, resolvedPlaylist);
                if (applied is not Outcome<bool>.Success { Value: var accepted })
                    return NativeBaselineFailure<bool, ReplicationState>(applied);
                if (!accepted)
                    return ReadReplicaState(page.LibraryId, current.Recipient, checkpoint);
            }
            if (page.ThroughPosition == current.Position)
                return ReadReplicaState(page.LibraryId, current.Recipient, checkpoint);
            var closed = FinishPlaylistRecipientLineage(current, page);
            return closed is Outcome<bool>.Success
                ? SaveReplicaCheckpoint(page.LibraryId, current.Recipient, page.ThroughPosition, snapshotRequired: false, checkpoint)
                : NativeBaselineFailure<bool, ReplicationState>(closed);
        }, token), token);

    /// <summary>Reopens the recipient admission only when the baseline, exact Host publication and native owner all agree.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation refuses replay substitution across positions, approved values and snapshots.</remarks>
    private Outcome<RegisteredNativeEditAdmission> ReadRegisteredNativeInbound(RegisteredNativeEditAuthority requested, RegisteredNativeEditPage page)
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativeEditAdmission>(scope);
        if (!RegisteredNativeEditWire.IsPage(authority.Access, authority.Recipient, page.AfterPosition, page) || page.Native is not { } publication ||
            publication.Receipt.OriginInstanceId == authority.Recipient)
            return new Outcome<RegisteredNativeEditAdmission>.Invalid([new("registered-native-edit-publication-invalid")]);

        var key = RegisteredInboundOperation(authority, page);
        var operations = PendingRecords();
        var prior = operations.FindById(RegisteredInboundOperationId(key));
        var reread = new NativeApplyJournalStorage(database).Read(key);
        if (reread.Failure != NativeJournalFailure.None)
            return NativeBaselineFailure<NativeApplyRecord?, RegisteredNativeEditAdmission>(NativeJournalOutcome(reread));
        var journal = reread.Value;
        if ((prior is null) != (journal is null) || prior is not null &&
            (!RegisteredRevocationText(prior, "CommandType", RegisteredNativeEditCommand) || !RegisteredRevocationText(prior, "IntentDigest", journal!.Approval.ApprovedIntentDigest) ||
            !prior["Payload"].IsDocument || !RegisteredNativeInboundSourceMatches(prior["Payload"].AsDocument, authority, page)))
            return new Outcome<RegisteredNativeEditAdmission>.Conflict("registered-native-edit-source-proof-changed", authority.Position);
        if (journal is { State: NativeApplyState.Prepared } &&
            !NativeInboundRecoveryEnvelope.CanReadPrepared(prior!["Payload"].AsDocument[NativeInboundRecoveryEnvelope.Column], authority.Binding))
            return new Outcome<RegisteredNativeEditAdmission>.Conflict("registered-native-edit-inbound-recovery-owner-changed", authority.Position);

        if (journal is { State: NativeApplyState.Applied })
            return authority.Position >= page.ThroughPosition && journal.Checkpoint == RegisteredInboundCheckpoint(authority, page) &&
                RegisteredRevocationText(prior!, "State", "Accepted") ? new Outcome<RegisteredNativeEditAdmission>.Success(new(authority, null, null, null, journal)) :
                    new Outcome<RegisteredNativeEditAdmission>.Conflict("registered-native-edit-recipient-receipt-mismatch", authority.Position);

        if (authority.Position != page.AfterPosition)
            return new Outcome<RegisteredNativeEditAdmission>.Conflict("registered-native-edit-feed-position-changed", authority.Position);
        var original = publication.HostApproval.Intent;
        var target = ReadDirectNativeEditMapping(authority.Binding, original.TargetKind, original.StableEntityId);
        var before = ReadDirectNativeEditMapping(authority.Binding, NativeEntityKind.Album, publication.Author.BeforeAlbumContextId);
        var after = ReadDirectNativeEditMapping(authority.Binding, NativeEntityKind.Album, publication.Author.AcceptedAlbumContextId);
        if (journal is null && ((original.Before is null) != (target is null) || (publication.Author.BeforeAlbumContextId is null) != (before is null) ||
            (publication.Author.AcceptedAlbumContextId is null) != (after is null)))
            return new Outcome<RegisteredNativeEditAdmission>.Conflict("registered-native-edit-target-mapping-unavailable", authority.Position);

        return new Outcome<RegisteredNativeEditAdmission>.Success(new(authority, target, before, after, journal));
    }

    /// <summary>Revalidates the exact durable immutable source envelope and transport placement.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories binds one original Host effect to the prepared Desktop scope.</remarks>
    private static bool RegisteredNativeInboundSourceMatches(BsonDocument payload, RegisteredNativeEditAuthority authority, RegisteredNativeEditPage page) =>
        payload["Version"].IsInt32 && payload["Version"].AsInt32 == 1 &&
        NativeBaselineGuid(payload["SnapshotId"], authority.Access.SnapshotId) && NativeBaselineGuid(payload["RecipientInstanceId"], authority.Recipient) &&
        payload["HostPosition"].IsInt64 && payload["HostPosition"].AsInt64 == page.ThroughPosition &&
        RegisteredRevocationText(payload, "OriginalApprovalDigest", page.Native!.Receipt.OriginalApprovalDigest) &&
        RegisteredRevocationText(payload, "PublicationDigest", RegisteredNativePublicationDigest(page.Native!));

    private static NativeReplicaOperationKey RegisteredInboundOperation(RegisteredNativeEditAuthority authority, RegisteredNativeEditPage page) =>
        page.Native!.HostApproval.Intent.Key with { AgreementId = authority.Access.Enrollment.AgreementId };

    private static string RegisteredInboundOperationId(NativeReplicaOperationKey key) =>
        $"native-registered-edit/{key.LibraryId:N}/{key.AgreementId:N}/{key.OriginInstanceId:N}/{key.OperationId:N}";

    private static NativeApplyCheckpoint RegisteredInboundCheckpoint(RegisteredNativeEditAuthority authority, RegisteredNativeEditPage page) =>
        new(NativeApplyRoute.RegisteredHost, authority.Recipient, null, page.AfterPosition, page.ThroughPosition);

    private static string RegisteredNativePublicationDigest(RegisteredNativeEditPublication publication) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(publication, RegisteredNativeEditJson.Default.RegisteredNativeEditPublication)));
}
