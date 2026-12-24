using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies one immutable locally accepted listener effect under its own registered snapshot.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-durable-reconciliation scope the original author, stable Item and local receipt.</remarks>
public sealed record RegisteredNativeListenerDelivery(NativeReplicaOperationKey Operation, Guid LocalCatalogId, Guid SnapshotId, long Position,
    long LocalRevision, LibraryRecordIntent Intent, Guid? PredecessorOperationId = null);

/// <summary>Submits a favorite or an immutable play from an approved native registered endpoint.</summary>
public sealed record SubmitRegisteredNativeListener(RegisteredNativeEditAccess Access, RegisteredNativeListenerDelivery Delivery);

/// <summary>Retains the exact SHA-256 and authoritative record receipt from the existing Host listener transaction.</summary>
public sealed record RegisteredNativeListenerReceipt(string DeliveryDigest, LibraryRecordReceipt Record);

/// <summary>Carries the original sidecar approval and its verified authoritative effect on the ordered Host feed.</summary>
public sealed record RegisteredNativeListenerPublication(RegisteredNativeListenerDelivery Delivery, RegisteredNativeListenerReceipt Receipt,
    CatalogFeedChange Effect);

/// <summary>Serializes and checks the original registered listener transfer and receipt.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(SubmitRegisteredNativeListener))]
[JsonSerializable(typeof(RegisteredNativeListenerDelivery))]
[JsonSerializable(typeof(RegisteredNativeListenerReceipt))]
[JsonSerializable(typeof(RegisteredNativeListenerPublication))]
public sealed partial class RegisteredNativeListenerJson : JsonSerializerContext
{
    public const string SubmitPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/listener";
    public static string SubmitPath(Guid library) => $"api/v1/libraries/{library:D}/native-replica-edits/listener";

    /// <summary>Fingerprints the local acceptance and exact binding before an authenticated transfer.</summary>
    public static string Digest(RegisteredNativeListenerDelivery value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Default.RegisteredNativeListenerDelivery)));

    /// <summary>Validates a typed app-owned listener record before opening either owning database.</summary>
    public static Guid Track(RegisteredNativeListenerDelivery? delivery)
    {
        if (delivery is not { Operation: { } operation, LocalRevision: > 0, Position: > 0 } ||
            operation.LibraryId == System.Guid.Empty || operation.AgreementId == System.Guid.Empty || operation.OriginInstanceId == System.Guid.Empty ||
            operation.OperationId == System.Guid.Empty || delivery.LocalCatalogId == System.Guid.Empty || delivery.SnapshotId == System.Guid.Empty ||
            delivery.PredecessorOperationId == System.Guid.Empty || delivery.PredecessorOperationId == operation.OperationId)
            return System.Guid.Empty;
        return delivery.Intent switch
        {
            LibraryRecordIntent.Favorite favorite when favorite.ExpectedRevision >= 0 && favorite.ExpectedRevision < delivery.LocalRevision => favorite.TrackId,
            LibraryRecordIntent.Play play when delivery.PredecessorOperationId is null && play.PlayId != System.Guid.Empty &&
                play.PlayedAtUtc.Offset == TimeSpan.Zero && play.PlayedAtUtc.UtcTicks > 0 => play.TrackId,
            _ => System.Guid.Empty
        };
    }

    /// <summary>Confirms the exact original author and effect before acknowledging its durable Host receipt.</summary>
    public static bool IsReceipt(RegisteredNativeListenerDelivery delivery, RegisteredNativeListenerReceipt? receipt)
    {
        if (Track(delivery) == System.Guid.Empty || receipt is not { Record: { } record })
            return false;
        var key = delivery.Operation;
        var expectedId = delivery.Intent is LibraryRecordIntent.Play play ? play.PlayId : LibraryRecordIdentity.Favorite(key.LibraryId, Track(delivery));
        return record.LibraryId == key.LibraryId && record.OriginInstanceId == key.OriginInstanceId && record.OperationId == key.OperationId &&
            record.RecordId == expectedId && record.RecordRevision >= 0 && record.FeedRevision >= record.RecordRevision &&
            string.Equals(receipt.DeliveryDigest, Digest(delivery), StringComparison.Ordinal);
    }
}
