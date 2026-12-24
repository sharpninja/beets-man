using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Returns the immutable author delivery head after checking both authenticated endpoints and their admitted baseline.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment limits native metadata progress to current accepted complete-replica scope.</remarks>
    internal Task<Outcome<long>> ReadDirectNativeEditHeadAsync(DirectNativeEditScope scope, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedRecipient, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<long>(repository =>
    {
        if (!DirectNativeEditDirection(scope, local, authenticatedRecipient) ||
            ResolveDirectNativeEditBinding(repository, scope, local, authenticatedRecipient) is not { } authority ||
            !TryDirectNativeEditCursor(scope, authority.IsBaselineSource ? authenticatedRecipient.InstanceId : local.InstanceId, authority.IsBaselineSource, out _))
            return NativeEditDenied<long>();
        var position = NativeDeliveryPositions(database, scope.LibraryId, scope.AuthorInstanceId, token).GetValueOrDefault(scope.AgreementId);
        return new Outcome<long>.Success(position);
    }, token), token);

    /// <summary>Reads one immutable metadata delivery and translates author-local Album keys to exact stable references.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract keeps each Item's separately mapped Album context and freezes the original author proof.</remarks>
    internal Task<Outcome<DirectNativeEditFrame?>> ReadDirectNativeEditOutboundAsync(DirectNativeEditPull pull, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedRecipient, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectNativeEditFrame?>(repository =>
    {
        var scope = pull.Scope;
        if (pull.Position <= 0 || !DirectNativeEditDirection(scope, local, authenticatedRecipient) ||
            ResolveDirectNativeEditBinding(repository, scope, local, authenticatedRecipient) is not { } authority ||
            !TryDirectNativeEditCursor(scope, authority.IsBaselineSource ? authenticatedRecipient.InstanceId : local.InstanceId, authority.IsBaselineSource, out _))
            return NativeEditDenied<DirectNativeEditFrame?>();
        return ReadDirectNativeEditFrame(scope, authority, pull.Position, token);
    }, token), token);

    /// <summary>Reads the same attributed frame for metadata delivery and the edit's authorized media request.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation gives both transports the exact outbox position and original proof.</remarks>
    private Outcome<DirectNativeEditFrame?> ReadDirectNativeEditFrame(DirectNativeEditScope scope, DirectNativeEditAuthority authority,
        long position, CancellationToken token)
    {
        var result = ReadNativeDelivery(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId, scope.RecipientInstanceId, position, out _, token);
        if (result is not Outcome<NativeEditDelivery?>.Success { Value: var delivery })
            return NativeBaselineFailure<NativeEditDelivery?, DirectNativeEditFrame?>(result);
        if (delivery is null)
            return new Outcome<DirectNativeEditFrame?>.Success(null);

        var intent = delivery.Approval.Intent;
        if (intent.LocalCatalogId != authority.Binding.LocalCatalogId ||
            !TryFindDirectNativeAlbum(authority.Binding, intent.Before?.AlbumNativeKey, out var before) ||
            !TryFindDirectNativeAlbum(authority.Binding, delivery.Readback.Record?.AlbumNativeKey, out var after))
            return new Outcome<DirectNativeEditFrame?>.Conflict("direct-native-edit-album-mapping-unavailable", null);
        var frame = new DirectNativeEditFrame(scope, delivery with { AcknowledgedNativeRevision = null }, before, after);
        return IsDirectNativeEditFrame(frame) ? new Outcome<DirectNativeEditFrame?>.Success(frame) :
            new Outcome<DirectNativeEditFrame?>.Invalid([new("direct-native-edit-frame-invalid")]);
    }

    /// <summary>Persists a recipient's exact acknowledgment only under the still-current admitted baseline.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation never advances a peer receipt across agreements, identities or native snapshots.</remarks>
    internal Task<Outcome<bool>> AcknowledgeDirectNativeEditOutboundAsync(DirectNativeEditAck acknowledgement, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedRecipient, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<bool>(repository =>
    {
        var scope = acknowledgement.Scope;
        var receipt = acknowledgement.Acknowledgment;
        if (!DirectNativeEditDirection(scope, local, authenticatedRecipient) || receipt.AgreementId != scope.AgreementId ||
            receipt.Key.LibraryId != scope.LibraryId || receipt.Key.OriginInstanceId != scope.AuthorInstanceId || receipt.RecipientInstanceId != scope.RecipientInstanceId ||
            ResolveDirectNativeEditBinding(repository, scope, local, authenticatedRecipient) is not { } authority ||
            !TryDirectNativeEditCursor(scope, authority.IsBaselineSource ? authenticatedRecipient.InstanceId : local.InstanceId, authority.IsBaselineSource, out _))
            return NativeEditDenied<bool>();
        var accepted = AcknowledgeNativeDelivery(receipt, token);
        return accepted is Outcome<NativeEditDelivery>.Success ? new Outcome<bool>.Success(true) : NativeBaselineFailure<NativeEditDelivery, bool>(accepted);
    }, token), token);

    /// <summary>Reads the exact cursor for one authenticated author in the active locally admitted baseline.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume allows reciprocal progress only after the recipient's durable receipt proves that metadata baseline.</remarks>
    internal Task<Outcome<long>> ReadDirectNativeEditInboundPositionAsync(DirectNativeEditScope scope, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<long>(repository =>
        DirectNativeEditDirection(scope, authenticatedAuthor, local) &&
        ResolveDirectNativeEditBinding(repository, scope, local, authenticatedAuthor) is { } authority &&
        TryDirectNativeEditCursor(scope, scope.AuthorInstanceId, authority.IsBaselineSource, out var position)
            ? new Outcome<long>.Success(position) : NativeEditDenied<long>(), token), token);

    /// <summary>Resolves a local writable catalog only from the active signed Direct terms and the exact observed baseline receipt.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-baseline-resume reject foreign owners, revoked peers and unconfirmed baselines.</remarks>
    private DirectNativeEditAuthority? ResolveDirectNativeEditBinding(DirectPeerAgreements repository, DirectNativeEditScope scope,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedPeer)
    {
        var state = repository.Find(scope.AgreementId);
        if (state is not { Transcript.Terms.IsCompleteNativeReplica: true } || state.Revision != scope.AgreementRevision ||
            state.Transcript.Terms.LibraryId != scope.LibraryId || !state.AllowsPeer(scope.AgreementId, local, authenticatedPeer, scope.ScopeDigest))
            return null;

        var row = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(NativeReplicaEnrollmentId(scope.LibraryId, scope.AgreementId));
        if (ReadNativeOutboxAgreement(row, scope.LibraryId) is not { } enrollment || row!["Transport"].AsString != "Direct" ||
            enrollment.RecipientInstanceId != authenticatedPeer.InstanceId || enrollment.ApprovalRevision != scope.AgreementRevision ||
            !string.Equals(enrollment.ScopeDigest, scope.ScopeDigest, StringComparison.Ordinal))
            return null;
        var owner = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindOne(Query.EQ("LocalCatalogId", enrollment.LocalCatalogId));
        if (owner is null || ReadNativeBinding(owner) is not { } binding || binding.LibraryId != scope.LibraryId)
            return null;

        var isSource = state.Transcript.Terms.BaselineSourceId == local.InstanceId;
        var admissions = database.GetCollection<BsonDocument>("direct_peer_admissions");
        var witness = admissions.FindById($"{(isSource ? authenticatedPeer.InstanceId : local.InstanceId):N}:{scope.BaselineSnapshotId:N}");
        if (witness is null || witness["ProposalId"].AsGuid != scope.AgreementId || witness["IntentDigest"].AsString != scope.ScopeDigest || !witness["Result"].IsDocument)
            return null;
        var evidence = witness["Result"].AsDocument;
        if (isSource)
            return witness["RequestKind"].AsString == DirectNativeSourceReceiptCommand && evidence["SourceInstanceId"].AsGuid == local.InstanceId &&
                evidence["RecipientInstanceId"].AsGuid == authenticatedPeer.InstanceId && evidence["LibraryId"].AsGuid == scope.LibraryId &&
                evidence["SnapshotId"].AsGuid == scope.BaselineSnapshotId && evidence["ReceiverCatalogId"].IsGuid && evidence["ReceiverCatalogId"].AsGuid != Guid.Empty &&
                evidence["AgreementRevision"].IsInt64 && evidence["AgreementRevision"].AsInt64 == scope.AgreementRevision &&
                IsNativeDigest(evidence["ManifestDigest"].AsString) && IsNativeDigest(evidence["MetadataApprovalDigest"].AsString)
                ? new(binding, true, evidence["ReceiverCatalogId"].AsGuid) : null;

        return witness["RequestKind"].AsString == DirectNativeAdmissionCommand && evidence["LocalInstanceId"].AsGuid == local.InstanceId &&
            evidence["JobId"].AsGuid == scope.BaselineSnapshotId && evidence["LocalCatalogId"].AsGuid == binding.LocalCatalogId &&
            evidence["ExpectedAgreementRevision"].IsInt64 && evidence["ExpectedAgreementRevision"].AsInt64 == scope.AgreementRevision &&
            evidence["SourceConfirmed"].IsBoolean && evidence["SourceConfirmed"].AsBoolean && NativeAdmissionPublished(local.InstanceId, scope.AgreementId, scope.BaselineSnapshotId)
            ? new(binding, false) : null;
    }

    /// <summary>Loads the exact native author cursor or initializes the source's reciprocal cursor at zero from proven scope.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume refuses to reset an existing scoped author position or adopt another snapshot.</remarks>
    private bool TryDirectNativeEditCursor(DirectNativeEditScope scope, Guid origin, bool mayInitialize, out long position)
    {
        position = 0;
        var cursors = database.GetCollection<BsonDocument>("direct_peer_checkpoints");
        var row = cursors.FindById($"{scope.AgreementId:N}:{origin:N}");
        if (row is null)
            return mayInitialize && AddNativeBaselineCheckpoint(cursors,
                new(scope.LibraryId, scope.AgreementId, origin, scope.BaselineSnapshotId), origin, position);
        if (row["LibraryId"].AsGuid != scope.LibraryId || row["AgreementId"].AsGuid != scope.AgreementId || row["OriginInstanceId"].AsGuid != origin ||
            row["ActiveSnapshotId"].AsGuid != scope.BaselineSnapshotId || !row["ThroughSequence"].IsInt64 || row["ThroughSequence"].AsInt64 < 0)
            return false;
        position = row["ThroughSequence"].AsInt64;
        return true;
    }

    /// <summary>Resolves the exact native Album reservation used by an authored operation.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract forbids substitution from album names or the author's integer key on the receiver.</remarks>
    private bool TryFindDirectNativeAlbum(NativeLibraryBinding binding, long? localKey, out Guid? stableAlbum)
    {
        stableAlbum = null;
        if (localKey is null)
            return true;
        var keys = database.GetCollection<BsonDocument>(NativeEntityKeys);
        var matched = keys.Find(Query.EQ("NativeKey", localKey.Value)).Select(ReadNativeKey)
            .OfType<NativeEntityKey>().Where(key => key.LibraryId == binding.LibraryId && key.LocalCatalogId == binding.LocalCatalogId &&
                key.EntityKind == NativeEntityKind.Album).Take(2).ToArray();
        if (matched.Length != 1)
            return false;
        stableAlbum = matched[0].StableEntityId;
        return true;
    }

    private static bool DirectNativeEditDirection(DirectNativeEditScope scope, DirectPeerPublicIdentity author, DirectPeerPublicIdentity recipient) =>
        scope is not null && scope.IsValid() && scope.AuthorInstanceId == author.InstanceId && scope.RecipientInstanceId == recipient.InstanceId;

    private static Outcome<T> NativeEditDenied<T>() => new Outcome<T>.Invalid([new("direct-native-edit-authority-unavailable")]);

    private sealed record DirectNativeEditAuthority(NativeLibraryBinding Binding, bool IsBaselineSource, Guid? ReceiverCatalogId = null);
}
