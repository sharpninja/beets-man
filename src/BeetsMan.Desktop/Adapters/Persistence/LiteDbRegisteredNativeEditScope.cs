using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Identifies the exact durable selected Desktop Registered Host baseline and catalog cursor.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume keeps admitted source proof distinct from later transport progress.</remarks>
internal sealed record RegisteredNativeEditAuthority(Guid Recipient, Guid Host, RegisteredNativeEditAccess Access, NativeLibraryBinding Binding, long Position);

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Finds the accepted baseline and exact live native authority before resuming registered metadata exchange.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment returns an unavailable scope after revocation instead of switching to the legacy projection.</remarks>
    internal Task<Outcome<RegisteredNativeEditAuthority?>> ReadRegisteredNativeEditAuthorityAsync(Guid library, Guid recipient, CancellationToken token) =>
        OnLaneAsync(() => ReadRegisteredNativeEditAuthority(library, recipient), token);

    /// <summary>Loads the next unacknowledged author outbox entry with stable Album references in the same owner view.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation resends the exact original delivery after interruption.</remarks>
    internal Task<Outcome<RegisteredNativeAuthorEdit?>> ReadRegisteredNativeEditOutboundAsync(RegisteredNativeEditAuthority requested, CancellationToken token) =>
        OnLaneAsync<RegisteredNativeAuthorEdit?>(() =>
        {
            var exact = CheckRegisteredNativeEditAuthority(requested);
            if (exact is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativeAuthorEdit?>(exact);
            var enrollment = authority.Access.Enrollment;
            var positions = NativeDeliveryRows(database, enrollment.LibraryId, authority.Recipient).SelectMany(NativeDeliveryTargets)
                .Where(target => NativeBaselineGuid(target["AgreementId"], enrollment.AgreementId) && target["AcknowledgedNativeRevision"].IsNull &&
                    target[RegisteredMetadataAuthorDisposition].IsNull)
                .Select(target => target["Position"].AsInt64).Order().ToArray();
            if (positions.Length == 0)
                return new Outcome<RegisteredNativeAuthorEdit?>.Success(null);
            var next = ReadNativeDelivery(enrollment.LibraryId, enrollment.AgreementId, authority.Recipient, authority.Host,
                positions[0], out _, token);
            if (next is not Outcome<NativeEditDelivery?>.Success { Value: { } delivery })
                return new Outcome<RegisteredNativeAuthorEdit?>.DependencyFailure("registered-native-edit-outbox-unavailable", true);
            return ProjectRegisteredNativeAuthorEdit(authority, delivery) is { } edit ? new Outcome<RegisteredNativeAuthorEdit?>.Success(edit) :
                new Outcome<RegisteredNativeAuthorEdit?>.Conflict("registered-native-edit-outbox-mapping-unavailable", authority.Position);
        }, token);

    /// <summary>Acknowledges one exact source effect only after the currently enrolled Host reports its durable receipt.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains the Host's distinct accepted native revision.</remarks>
    internal Task<Outcome<bool>> AcknowledgeRegisteredNativeEditAsync(RegisteredNativeEditAuthority authority, RegisteredNativeAuthorEdit author,
        RegisteredNativeEditReceipt receipt, CancellationToken token) =>
        OnLaneAsync(() => Transact(() => AcknowledgeRegisteredNativeEdit(authority, author, receipt, token), token), token);

    /// <summary>Locates the baseline snapshot by both its local approval and the active current replica binding.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories validates canonical checkpoint, pending receipt and local catalog agreement together.</remarks>
    private Outcome<RegisteredNativeEditAuthority?> ReadRegisteredNativeEditAuthority(Guid library, Guid recipient)
    {
        var jobs = PendingRecords().Find(Query.And(Query.EQ("LibraryId", library), Query.EQ("OriginInstanceId", recipient)))
            .Where(row => RegisteredRevocationText(row, "CommandType", RegisteredNativeBaselineCommand) && RegisteredRevocationText(row, "State", "Accepted"))
            .Take(2).ToArray();
        if (jobs.Length == 0)
            return new Outcome<RegisteredNativeEditAuthority?>.Success(null);
        if (jobs.Length != 1 || jobs[0] is not { } job || !job["AgreementId"].IsGuid || !job["OperationId"].IsGuid ||
            !job["Payload"].IsDocument || !job["BaselineReceipt"].IsDocument || !job["IntentDigest"].IsString)
            return DenyRegisteredNativeEditAuthority();

        var agreement = job["AgreementId"].AsGuid;
        var snapshot = job["OperationId"].AsGuid;
        var payload = job["Payload"].AsDocument;
        var receipt = job["BaselineReceipt"].AsDocument;
        var checkpoint = CatalogCheckpoint(library);
        if (agreement == Guid.Empty || snapshot == Guid.Empty || !payload["LocalCatalogId"].IsGuid || !payload["SourceInstanceId"].IsGuid ||
            !payload["AgreementRevision"].IsInt64 || IsRegisteredNativeReplicaRevoked(library, agreement, recipient) ||
            checkpoint is null || !NativeBaselineGuid(checkpoint["LibraryId"], library) || !NativeBaselineGuid(checkpoint["OriginInstanceId"], recipient) ||
            !NativeBaselineGuid(checkpoint["LastSnapshotId"], snapshot) || !checkpoint["AppliedRevision"].IsInt64 ||
            !checkpoint["SnapshotRequired"].IsBoolean || checkpoint["SnapshotRequired"].AsBoolean ||
            !receipt["StartingCheckpoint"].IsInt64 || receipt["StartingCheckpoint"].AsInt64 < 0 ||
            checkpoint["AppliedRevision"].AsInt64 < receipt["StartingCheckpoint"].AsInt64 ||
            !receipt["ManifestDigest"].IsString || !IsNativeDigest(receipt["ManifestDigest"].AsString) ||
            !receipt["ApprovalDigest"].IsString || !IsNativeDigest(receipt["ApprovalDigest"].AsString))
            return DenyRegisteredNativeEditAuthority();

        var projected = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(NativeReplicaEnrollmentId(library, agreement));
        if (projected is null || !RegisteredRevocationText(projected, "Transport", nameof(NativeApplyRoute.RegisteredHost)) ||
            ReadNativeOutboxAgreement(projected, library) is not { } approval || approval.RecipientInstanceId == recipient ||
            approval.LocalCatalogId != payload["LocalCatalogId"].AsGuid || approval.RecipientInstanceId != payload["SourceInstanceId"].AsGuid ||
            approval.ApprovalRevision != payload["AgreementRevision"].AsInt64 || !RegisteredRevocationText(job, "IntentDigest", approval.ScopeDigest))
            return DenyRegisteredNativeEditAuthority();

        var catalog = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(approval.LocalCatalogId);
        if (catalog is null || ReadNativeBinding(catalog) is not { } binding || binding.LibraryId != library || binding.LocalCatalogId != approval.LocalCatalogId)
            return DenyRegisteredNativeEditAuthority();

        var access = new RegisteredNativeEditAccess(new(library, agreement, approval.ApprovalRevision, approval.ScopeDigest),
            snapshot, binding.LocalCatalogId, receipt["StartingCheckpoint"].AsInt64, receipt["ManifestDigest"].AsString, receipt["ApprovalDigest"].AsString);
        return new Outcome<RegisteredNativeEditAuthority?>.Success(new(recipient, approval.RecipientInstanceId, access, binding, checkpoint["AppliedRevision"].AsInt64));
    }

    private static Outcome<RegisteredNativeEditAuthority?> DenyRegisteredNativeEditAuthority() =>
        new Outcome<RegisteredNativeEditAuthority?>.Conflict("registered-native-edit-authority-unavailable", null);

    /// <summary>Fences stale in-flight reads and writes against the retained current approval and immutable local paths.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment forbids use after binding or approval changes.</remarks>
    private Outcome<RegisteredNativeEditAuthority> CheckRegisteredNativeEditAuthority(RegisteredNativeEditAuthority requested)
    {
        var stored = ReadRegisteredNativeEditAuthority(requested.Access.Enrollment.LibraryId, requested.Recipient);
        if (stored is not Outcome<RegisteredNativeEditAuthority?>.Success { Value: var authority })
            return NativeBaselineFailure<RegisteredNativeEditAuthority?, RegisteredNativeEditAuthority>(stored);
        return authority is not null && authority.Access == requested.Access && authority.Host == requested.Host &&
            authority.Binding.LocalCatalogId == requested.Binding.LocalCatalogId && authority.Binding.Revision == requested.Binding.Revision
            ? new Outcome<RegisteredNativeEditAuthority>.Success(authority) :
                new Outcome<RegisteredNativeEditAuthority>.Conflict("registered-native-edit-authority-changed", requested.Position);
    }

    /// <summary>Constructs an immutable outbound edit only when native Album IDs still resolve to the exact stable keys.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract keeps Album context separate from physical local IDs.</remarks>
    private RegisteredNativeAuthorEdit? ProjectRegisteredNativeAuthorEdit(RegisteredNativeEditAuthority authority, NativeEditDelivery delivery)
    {
        if (!TryFindDirectNativeAlbum(authority.Binding, delivery.Approval.Intent.Before?.AlbumNativeKey, out var before) ||
            !TryFindDirectNativeAlbum(authority.Binding, delivery.Readback.Record?.AlbumNativeKey, out var after))
            return null;
        return new(1, delivery.Position, delivery.Approval, delivery.Readback, delivery.AcceptedNativeRevision, before, after, delivery.ImportMedia);
    }

    /// <summary>Records only an exact original author outbox success by the current registered recipient.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation prevents peer echo and delivery position forgery.</remarks>
    private Outcome<bool> AcknowledgeRegisteredNativeEdit(RegisteredNativeEditAuthority requested, RegisteredNativeAuthorEdit author,
        RegisteredNativeEditReceipt receipt, CancellationToken token)
    {
        var checkedScope = CheckRegisteredNativeEditAuthority(requested);
        if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, bool>(checkedScope);
        var access = authority.Access;
        if (!RegisteredNativeEditWire.IsAuthorReceipt(new(access, author), authority.Recipient, receipt))
            return new Outcome<bool>.Conflict("registered-native-edit-author-receipt-mismatch", authority.Position);
        var operation = author.Approval.Intent.Key;
        var found = ReadNativeDelivery(operation.LibraryId, access.Enrollment.AgreementId, authority.Recipient, authority.Host,
            author.Position, out _, token);
        if (found is not Outcome<NativeEditDelivery?>.Success { Value: { } stored } ||
            ProjectRegisteredNativeAuthorEdit(authority, stored) is not { } exact ||
            RegisteredNativeEditJson.Fingerprint(new(access, exact)) != RegisteredNativeEditJson.Fingerprint(new(access, author)))
            return new Outcome<bool>.Conflict("registered-native-edit-author-outbox-mismatch", authority.Position);
        var saved = AcknowledgeNativeDelivery(new NativeEditDeliveryAcknowledgment(stored.Key, access.Enrollment.AgreementId, authority.Host,
            author.Position, author.Approval.ApprovedIntentDigest, receipt.HostNativeRevision), token);
        if (saved is not Outcome<NativeEditDelivery>.Success)
            return NativeBaselineFailure<NativeEditDelivery, bool>(saved);
        return RecordRegisteredEditMediaUpload(authority, author, receipt)
            ? new Outcome<bool>.Success(true)
            : new Outcome<bool>.DependencyFailure("registered-edit-media-author-work-not-recorded", true);
    }
}
