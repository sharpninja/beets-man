using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Choice = BeetsMan.Host.Contracts.V1.RegisteredNativeAppConflictChoice;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies which local owner holds the unresolved Registered review.</summary>
public enum RegisteredNativeMetadataConflictLocation { HostAuthor = 1, DesktopRecipient = 2 }

/// <summary>Names a present native edition or an independently observed absence with its local reservation.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract keeps wire values, stable Album context, and owner-scoped assigned identities explicit.</remarks>
public sealed record RegisteredNativeMetadataEdition(long NativeRevision, long? NativeKey, string? NativeIdentity, Guid? StableAlbumId,
    NativeEntityRecord? Record)
{
    /// <summary>Compares the exact owner observation semantically across detached array instances.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes equal editable values from the same current owner revision.</remarks>
    public bool Matches(RegisteredNativeMetadataEdition other) =>
        NativeRevision == other.NativeRevision && NativeKey == other.NativeKey &&
        string.Equals(NativeIdentity, other.NativeIdentity, StringComparison.Ordinal) && StableAlbumId == other.StableAlbumId &&
        (Record is null || other.Record is null ? Record is null && other.Record is null :
            string.Equals(RegisteredNativeMetadataSettlementProtocol.Digest(Record),
                RegisteredNativeMetadataSettlementProtocol.Digest(other.Record), StringComparison.Ordinal));

    /// <summary>Compares transferable values without copying or adopting the source owner's physical key.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract remaps optional Album identity independently of local beets keys.</remarks>
    public bool SameValue(RegisteredNativeMetadataEdition other) => StableAlbumId == other.StableAlbumId &&
        NativeMetadataReplicaValues.SameEditableValues(Record, other.Record);
}

/// <summary>Identifies one exact held review under the current approved Registered enrollment and its original source proof.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-durable-reconciliation keep the blocked author and global Host order distinct.</remarks>
public sealed record RegisteredNativeMetadataReview(RegisteredNativeEditAccess Access, Guid RecipientInstanceId,
    RegisteredNativeMetadataConflictLocation Location, NativeReplicaOperationKey Original, Guid ConflictId, Guid StableEntityId, NativeEntityKind Kind,
    long? AuthorPosition, long? HostPosition, string OriginalApprovalDigest, string OwningApprovalDigest,
    string HeldEvidenceDigest, RegisteredNativeMetadataEdition Host, RegisteredNativeMetadataEdition Desktop,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativeMetadataLineage? Lineage = null);

/// <summary>Pins the ordered authoritative same-entity effects between an original held position and the currently reviewed Host edition.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation each matching event must still be independently consumed at its own position.</remarks>
public sealed record RegisteredNativeMetadataLineage(long OriginalPosition, string OriginalPublicationDigest,
    ImmutableArray<RegisteredNativeMetadataLineageLink> Later);

/// <summary>Identifies the exact next same-entity publication and resulting Host native edition in one approved source lineage.</summary>
public sealed record RegisteredNativeMetadataLineageLink(long HostPosition, Guid OriginInstanceId, Guid OperationId, string PublicationDigest,
    string AcceptedEditionDigest);

/// <summary>Requests the current selected Host's exact edition of the original held source.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation the Host independently validates its retained proof before returning a candidate.</remarks>
public sealed record ReadRegisteredNativeMetadataSettlement(RegisteredNativeEditAccess Access, RegisteredNativeMetadataConflictLocation Location,
    NativeReplicaOperationKey Original, long Position, string OriginalApprovalDigest, RegisteredNativeAuthorEdit? Author = null);

/// <summary>Returns only the verified current Host edition and exact independently identified original source attributes.</summary>
public sealed record RegisteredNativeMetadataHostReview(RegisteredNativeEditAccess Access, NativeReplicaOperationKey Original,
    Guid StableEntityId, NativeEntityKind Kind, long Position, string OriginalApprovalDigest, string SourceProofDigest,
    RegisteredNativeMetadataEdition Host, Guid? HostConflictId = null, string? HostOwningApprovalDigest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativeMetadataLineage? Lineage = null);

/// <summary>Submits exactly one explicitly chosen Registered resolution against both retained editions.</summary>
public sealed record ResolveRegisteredNativeMetadataSettlement(RegisteredNativeMetadataReview Review, Guid ResolutionOperationId,
    RegisteredNativeAppConflictChoice Choice, string HostSourceProofDigest, RegisteredNativeAuthorEdit? Author = null,
    RegisteredNativeMetadataLocalProof? LocalProof = null);

/// <summary>Distinguishes a fresh owning native write from an explicitly reviewed independently observed equivalent edition.</summary>
public enum RegisteredNativeMetadataSettlementProof { Applied = 1, Observed = 2 }

/// <summary>Identifies the Desktop owner observation made while settling a Host-held Keep Host approval.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation author order advances only after the exact locally approved convergence is proved.</remarks>
public sealed record RegisteredNativeMetadataLocalProof(RegisteredNativeMetadataSettlementProof Proof, RegisteredNativeMetadataEdition Verified,
    NativeApprovedOperation? Approval = null, NativeMutationReadback? Readback = null);

/// <summary>Returns the exact approved settlement and its independently verified owner and positions without synthesizing an original apply.</summary>
public sealed record RegisteredNativeMetadataSettlementReceipt(Guid ResolutionOperationId, string RequestDigest,
    NativeReplicaOperationKey Original, Guid ConflictId, RegisteredNativeAppConflictChoice Choice,
    RegisteredNativeMetadataSettlementProof Proof, RegisteredNativeMetadataEdition Verified,
    long? SettledAuthorPosition, long? SettledHostPosition, long? PublishedHostPosition);

/// <summary>Carries one authoritative settlement event using independent prior and accepted Host editions.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation leaves the original publication immutable and carries no physical audio effect.</remarks>
public sealed record RegisteredNativeMetadataSettlementPublication(Guid LibraryId, Guid OriginInstanceId, Guid OperationId,
    Guid StableEntityId, NativeEntityKind Kind, long HostPosition, RegisteredNativeMetadataEdition Previous, RegisteredNativeMetadataEdition Accepted,
    string RequestDigest, RegisteredNativeMetadataSettlementProof Proof, NativeApprovedOperation? HostApproval = null, NativeMutationReadback? HostReadback = null);

/// <summary>Encodes and verifies exact Registered metadata settlements for source-generated deployment and durable restart.</summary>
public static class RegisteredNativeMetadataSettlementProtocol
{
    public const string ReviewPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/settlement-review";
    public const string SubmitPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/settle";
    public static string ReviewPath(Guid library) => $"api/v1/libraries/{library:D}/native-replica-edits/settlement-review";
    public static string SubmitPath(Guid library) => $"api/v1/libraries/{library:D}/native-replica-edits/settle";

    /// <summary>Checks exact expected native ownership or a well-formed reservation-backed absence.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract accepts a fresh owning identity only within its own scope.</remarks>
    public static bool IsEdition(RegisteredNativeMetadataEdition? edition, NativeEntityKind kind)
    {
        if (edition is not { NativeRevision: >= 0 } || edition.StableAlbumId == Guid.Empty || kind is not (NativeEntityKind.Item or NativeEntityKind.Album) ||
            (kind == NativeEntityKind.Album && edition.StableAlbumId is not null))
            return false;
        if (edition.NativeRevision == 0)
            return edition.NativeKey is null && edition.NativeIdentity is null && edition.Record is null && edition.StableAlbumId is null;
        if (edition.NativeKey is not > 0 || !NativeReplicaEnrollmentProtocol.IsScopeDigest(edition.NativeIdentity))
            return false;
        return edition.Record is { } record
            ? record.Kind == kind && record.NativeKey == edition.NativeKey && record.IdentityDigest == edition.NativeIdentity &&
              (record.AlbumNativeKey is null) == (edition.StableAlbumId is null) && record.Fields is not null
            : edition.StableAlbumId is null;
    }

    /// <summary>Validates the original source and decides which position belongs to the holding role.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation rejects swapped cursors or changed owners before settling.</remarks>
    public static bool IsReview(RegisteredNativeMetadataReview? review) =>
        review is { Access.Enrollment: { } enrollment, Original: { } original } && ValidScope(review.Access, original) &&
        review.ConflictId != Guid.Empty && review.StableEntityId != Guid.Empty && review.RecipientInstanceId != Guid.Empty &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(review.OriginalApprovalDigest) &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(review.OwningApprovalDigest) && NativeReplicaEnrollmentProtocol.IsScopeDigest(review.HeldEvidenceDigest) &&
        IsEdition(review.Host, review.Kind) && IsEdition(review.Desktop, review.Kind) &&
        (review.Location switch
        {
            RegisteredNativeMetadataConflictLocation.HostAuthor => review.AuthorPosition is > 0 && review.HostPosition is null &&
                original.OriginInstanceId == review.RecipientInstanceId && review.Lineage is null,
            RegisteredNativeMetadataConflictLocation.DesktopRecipient => review.AuthorPosition is null &&
                review.HostPosition is { } hostPosition && hostPosition > review.Access.StartingCheckpoint && original.OriginInstanceId != review.RecipientInstanceId &&
                IsLineage(review.Lineage, hostPosition, review.Host),
            _ => false
        });

    /// <summary>Verifies request identity independently of native apply and receipt states.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract binds current authority, original operation shape and the chosen reviewed direction.</remarks>
    public static bool IsRequest(ResolveRegisteredNativeMetadataSettlement? request) =>
        request is { Review: { } review, Choice: Choice.KeepHost or Choice.KeepLocal } && IsReview(review) &&
        request.ResolutionOperationId != Guid.Empty && request.ResolutionOperationId != review.Original.OperationId &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(request.HostSourceProofDigest) &&
        (review.Lineage is null || review.Lineage.OriginalPublicationDigest == request.HostSourceProofDigest) &&
        (review.Location == RegisteredNativeMetadataConflictLocation.HostAuthor
            ? request.Author is { Approval.Intent: { } intent } author && (intent.Key with { AgreementId = review.Access.Enrollment.AgreementId }) == review.Original &&
              author.Position == review.AuthorPosition && author.Approval.ApprovedIntentDigest == review.OriginalApprovalDigest
            : request.Author is null) &&
        (review.Location == RegisteredNativeMetadataConflictLocation.HostAuthor && request.Choice == Choice.KeepHost
            ? IsLocalProof(request.LocalProof, request.ResolutionOperationId, review)
            : request.LocalProof is null);

    /// <summary>Validates a Desktop proof before the Host can change the original author position.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract prevents bare absence or an unrelated Native worker marker becoming an author receipt.</remarks>
    private static bool IsLocalProof(RegisteredNativeMetadataLocalProof? proof, Guid operation, RegisteredNativeMetadataReview review)
    {
        if (proof is null || !IsEdition(proof.Verified, review.Kind) || !proof.Verified.SameValue(review.Host))
            return false;
        if (proof.Proof == RegisteredNativeMetadataSettlementProof.Observed)
            return proof.Approval is null && proof.Readback is null && proof.Verified.Matches(review.Desktop);
        return proof is { Proof: RegisteredNativeMetadataSettlementProof.Applied, Approval: { Intent: { } intent } approval, Readback: { } readback } &&
            intent.LocalCatalogId == review.Access.LocalCatalogId && intent.Key == new NativeReplicaOperationKey(review.Original.LibraryId,
                review.Access.Enrollment.AgreementId, review.RecipientInstanceId, operation) &&
            intent.StableEntityId == review.StableEntityId && intent.TargetKind == review.Kind && intent.FileEffect is null &&
            intent.ExpectedNativeRevision == (review.Desktop.NativeRevision > 0 ? review.Desktop.NativeRevision : null) &&
            intent.Restoration == RestorationFor(review.Desktop) &&
            NativeMetadataReplicaValues.SameEditableValues(intent.Before, review.Desktop.Record) &&
            readback.OwningOperation == intent.Key && readback.OwningApprovalDigest == approval.ApprovedIntentDigest &&
            NativeApprovalDigest.Compute(intent) == approval.ApprovedIntentDigest && readback.WasRemoved == (readback.Record is null) &&
            readback.NativeKey == proof.Verified.NativeKey && proof.Verified.NativeRevision == review.Desktop.NativeRevision + 1 &&
            NativeMetadataReplicaValues.SameEditableValues(readback.Record, proof.Verified.Record);
    }

    /// <summary>Checks the receipt against the selected exact request and each independently ordered receipt position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation never permits an original source position to identify a successor.</remarks>
    public static bool IsReceipt(ResolveRegisteredNativeMetadataSettlement request, RegisteredNativeMetadataSettlementReceipt? receipt) =>
        IsRequest(request) && receipt is { Proof: RegisteredNativeMetadataSettlementProof.Applied or RegisteredNativeMetadataSettlementProof.Observed } &&
        receipt.ResolutionOperationId == request.ResolutionOperationId && receipt.RequestDigest == Digest(request) &&
        receipt.Original == request.Review.Original && receipt.ConflictId == request.Review.ConflictId && receipt.Choice == request.Choice &&
        IsEdition(receipt.Verified, request.Review.Kind) && receipt.Verified.SameValue(request.Choice == Choice.KeepHost ? request.Review.Host : request.Review.Desktop) &&
        receipt.SettledAuthorPosition == request.Review.AuthorPosition && receipt.SettledHostPosition == request.Review.HostPosition &&
        (receipt.PublishedHostPosition is null || receipt.PublishedHostPosition > (request.Review.HostPosition ?? request.Review.Access.StartingCheckpoint));

    /// <summary>Checks immutable owner evidence carried by one Host settlement feed entry.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract refuses original-operation or audio proof substitutions in the new typed path.</remarks>
    public static bool IsPublication(RegisteredNativeMetadataSettlementPublication? publication, Guid library, long position)
    {
        if (publication is null || publication.LibraryId != library || publication.HostPosition != position || position <= 0 ||
            publication.OriginInstanceId == Guid.Empty || publication.OperationId == Guid.Empty || publication.StableEntityId == Guid.Empty ||
            !NativeReplicaEnrollmentProtocol.IsScopeDigest(publication.RequestDigest) || !IsEdition(publication.Previous, publication.Kind) ||
            !IsEdition(publication.Accepted, publication.Kind))
            return false;
        if (publication.Proof == RegisteredNativeMetadataSettlementProof.Observed)
            return publication.HostApproval is null && publication.HostReadback is null;
        return publication.Proof == RegisteredNativeMetadataSettlementProof.Applied &&
            publication is { HostApproval: { Intent: { } intent } approval, HostReadback: { } readback } &&
            intent.LocalCatalogId == library && intent.Key.LibraryId == library && intent.Key.OperationId == publication.OperationId &&
            intent.Key.OriginInstanceId == publication.OriginInstanceId && intent.FileEffect is null && intent.TargetKind == publication.Kind &&
            intent.StableEntityId == publication.StableEntityId && readback.Kind == publication.Kind &&
            readback.OwningOperation == intent.Key && readback.OwningApprovalDigest == approval.ApprovedIntentDigest &&
            NativeApprovalDigest.Compute(intent) == approval.ApprovedIntentDigest && readback.WasRemoved == (readback.Record is null) &&
            readback.NativeKey == publication.Accepted.NativeKey &&
            NativeMetadataReplicaValues.SameEditableValues(publication.Accepted.Record, readback.Record);
    }

    public static string Digest(ResolveRegisteredNativeMetadataSettlement value) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value, RegisteredNativeMetadataSettlementJson.Default.ResolveRegisteredNativeMetadataSettlement)));

    public static string Digest(NativeEntityRecord value) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value, RegisteredNativeMetadataSettlementJson.Default.NativeEntityRecord)));

    public static string Digest(RegisteredNativeMetadataSettlementPublication value) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value, RegisteredNativeMetadataSettlementJson.Default.RegisteredNativeMetadataSettlementPublication)));

    public static string Digest(RegisteredNativeEditPublication value) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value, RegisteredNativeEditJson.Default.RegisteredNativeEditPublication)));

    public static string Digest(RegisteredNativeEditConflict value) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value, RegisteredNativeMetadataSettlementJson.Default.RegisteredNativeEditConflict)));

    /// <summary>Checks the original, chronological links and exact newest confirmed Host edition.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract bounds and authenticates optional descendant evidence independently from the normal cursor.</remarks>
    public static bool IsLineage(RegisteredNativeMetadataLineage? lineage, long originalPosition, RegisteredNativeMetadataEdition current)
    {
        if (lineage is null)
            return true;
        if (lineage.OriginalPosition != originalPosition || originalPosition <= 0 || lineage.Later.IsDefaultOrEmpty ||
            !NativeReplicaEnrollmentProtocol.IsScopeDigest(lineage.OriginalPublicationDigest))
            return false;
        var position = originalPosition;
        var operations = new HashSet<(Guid Origin, Guid Operation)>();
        foreach (var step in lineage.Later)
        {
            if (step is null || step.HostPosition <= position || step.OriginInstanceId == Guid.Empty || step.OperationId == Guid.Empty ||
                !operations.Add((step.OriginInstanceId, step.OperationId)) || !NativeReplicaEnrollmentProtocol.IsScopeDigest(step.PublicationDigest) ||
                !NativeReplicaEnrollmentProtocol.IsScopeDigest(step.AcceptedEditionDigest))
                return false;
            position = step.HostPosition;
        }
        return lineage.Later[^1].AcceptedEditionDigest == Digest(current);
    }

    /// <summary>Hashes a complete accepted edition including the native identity and owner revision.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract a later same-value foreign owner cannot qualify as this lineage.</remarks>
    public static string Digest(RegisteredNativeMetadataEdition value) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value, RegisteredNativeMetadataSettlementJson.Default.RegisteredNativeMetadataEdition)));

    /// <summary>Compares the exact ordered retained source links across independent wire deserialization.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation a changed latest source requires renewed approval.</remarks>
    public static bool SameLineage(RegisteredNativeMetadataLineage? first, RegisteredNativeMetadataLineage? second) =>
        first is null || second is null ? first is null && second is null : first.OriginalPosition == second.OriginalPosition &&
            first.OriginalPublicationDigest == second.OriginalPublicationDigest && first.Later.SequenceEqual(second.Later);

    /// <summary>Translates the chosen complete edition using only the physical owner and locally resolved Album mapping.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract treats absence, ordinary metadata editing and reviewed reservation restoration separately.</remarks>
    public static NativeApplyIntent? MakeIntent(NativeReplicaOperationKey key, Guid localCatalog, Guid stable, NativeEntityKind kind,
        RegisteredNativeMetadataEdition current, RegisteredNativeMetadataEdition desired, long? destinationAlbum)
    {
        if (!IsEdition(current, kind) || !IsEdition(desired, kind) || current.NativeRevision >= long.MaxValue || current.SameValue(desired) ||
            (desired.StableAlbumId is null) != (destinationAlbum is null) ||
            (current.Record is { } before && desired.Record is { } after &&
                !string.Equals(before.RelativeAudioPath, after.RelativeAudioPath, StringComparison.Ordinal)))
            return null;
        var accepted = desired.Record is { } choice ? NativeMetadataReplicaValues.Translate(choice, current.Record?.NativeKey,
            current.Record?.IdentityDigest, destinationAlbum, current.Record) : null;
        return new NativeApplyIntent(1, key, localCatalog, kind, stable, current.Record, accepted, null,
            current.NativeRevision > 0 ? current.NativeRevision : null, RestorationFor(current));
    }

    private static NativeRestorationFence? RestorationFor(RegisteredNativeMetadataEdition current) =>
        current is { Record: null, NativeKey: { } key, NativeIdentity: { } identity, NativeRevision: > 0 }
            ? new(key, identity, current.NativeRevision) : null;

    private static bool ValidScope(RegisteredNativeEditAccess access, NativeReplicaOperationKey operation) => access.Enrollment is { } enrollment &&
        enrollment.LibraryId == operation.LibraryId && enrollment.AgreementId == operation.AgreementId && enrollment.LibraryId != Guid.Empty &&
        enrollment.AgreementId != Guid.Empty && enrollment.AgreementRevision > 0 && operation.OriginInstanceId != Guid.Empty && operation.OperationId != Guid.Empty &&
        access.SnapshotId != Guid.Empty && access.LocalCatalogId != Guid.Empty && access.StartingCheckpoint >= 0 &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(enrollment.ScopeDigest) && NativeReplicaEnrollmentProtocol.IsScopeDigest(access.ManifestDigest) &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(access.LocalApprovalDigest);
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ReadRegisteredNativeMetadataSettlement))]
[JsonSerializable(typeof(RegisteredNativeMetadataHostReview))]
[JsonSerializable(typeof(RegisteredNativeMetadataReview))]
[JsonSerializable(typeof(ResolveRegisteredNativeMetadataSettlement))]
[JsonSerializable(typeof(RegisteredNativeMetadataSettlementReceipt))]
[JsonSerializable(typeof(RegisteredNativeMetadataSettlementPublication))]
[JsonSerializable(typeof(RegisteredNativeEditConflict))]
[JsonSerializable(typeof(RegisteredNativeMetadataEdition))]
[JsonSerializable(typeof(NativeEntityRecord))]
public sealed partial class RegisteredNativeMetadataSettlementJson : JsonSerializerContext;
