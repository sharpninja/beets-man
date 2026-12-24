using System.Collections.Immutable;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Identifies one native edit on its originating desktop.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities pins the approved library, author, and operation independently of delivery routes.</remarks>
public sealed record NativeEditOutboxKey(Guid LibraryId, Guid OriginInstanceId, Guid OperationId);

/// <summary>Retains the typed reviewed native edit and durable accepted local revision, if available.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation resumes exact prepared work and preserves original local acceptance.</remarks>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track can carry separately verified guided import media on an Item.</remarks>
public sealed record NativeEditOutboxEntry(NativeEditOutboxKey Key, Guid BatchId, Guid ReviewId, Guid ApprovalOperationId,
    NativeApprovedOperation Approval, NativeLibraryLocations Locations, long? AcceptedNativeRevision, NativeMutationReadback? Readback,
    NativeImportedMedia? ImportMedia = null);

/// <summary>Identifies one immutable outbound edit assigned to an approved recipient.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation separates local acceptance from each agreement's ordered delivery position.</remarks>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track transmits the verified media generation with its exact Item effect.</remarks>
public sealed record NativeEditDelivery(NativeEditOutboxKey Key, Guid AgreementId, Guid RecipientInstanceId, long Position,
    NativeApprovedOperation Approval, NativeMutationReadback Readback, long AcceptedNativeRevision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? AcknowledgedNativeRevision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeImportedMedia? ImportMedia = null);

/// <summary>Attests that the specified recipient accepted one exact published native effect.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains the original recipient, operation and readback position on replay.</remarks>
public sealed record NativeEditDeliveryAcknowledgment(NativeEditOutboxKey Key, Guid AgreementId, Guid RecipientInstanceId,
    long Position, string ApprovalDigest, long AcceptedNativeRevision);

/// <summary>Owns local approved edits and their independent native delivery positions.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories persists only approved native operations and finalizes delivery within the owning batch transaction.</remarks>
public interface INativeEditOutbox
{
    /// <summary>Pins the exact ordered native metadata review before any external native effects begin.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit validates the durable review and original approval operation.</remarks>
    Task<Outcome<ImmutableArray<NativeEditOutboxEntry>>> PrepareNativeEditBatchAsync(LibraryBatchScope scope, LibraryBatchReview review,
        Guid approvalOperationId, CancellationToken cancellationToken);

    /// <summary>Commits independently verified local metadata and its scoped mapped revision.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reopens the native result before it can become eligible for delivery.</remarks>
    Task<Outcome<NativeEditOutboxEntry>> CompleteNativeEditAsync(NativeEditOutboxKey key, NativeApplyVerification verification,
        CancellationToken cancellationToken);

    /// <summary>Reads the last assigned position for the exact author and agreement, or zero for an empty feed.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume pins an application-authored baseline to the native outbox position.</remarks>
    Task<Outcome<long>> ReadNativeEditDeliveryPositionAsync(Guid libraryId, Guid agreementId, Guid originInstanceId,
        CancellationToken cancellationToken);

    /// <summary>Reads the exact position for a currently approved recipient.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation limits delivery to immutable authorized positions.</remarks>
    Task<Outcome<NativeEditDelivery?>> ReadNativeEditDeliveryAsync(Guid libraryId, Guid agreementId, Guid originInstanceId,
        Guid recipientInstanceId, long position, CancellationToken cancellationToken);

    /// <summary>Accepts an exact durable recipient acknowledgment without changing any other position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation refuses stale, foreign or changed acknowledgments.</remarks>
    Task<Outcome<NativeEditDelivery>> AcknowledgeNativeEditDeliveryAsync(NativeEditDeliveryAcknowledgment acknowledgement,
        CancellationToken cancellationToken);
}
