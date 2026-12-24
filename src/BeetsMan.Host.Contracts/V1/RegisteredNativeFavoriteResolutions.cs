using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using FavoriteChoice = BeetsMan.Host.Contracts.V1.RegisteredNativeAppConflictChoice;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies the exact competing Host favorite and original locally approved favorite in a selected replica.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation fences review to the original delivery and Host record.</remarks>
public sealed record RegisteredNativeFavoriteConflict(NativeReplicaOperationKey LocalOperation, Guid LocalCatalogId, Guid SnapshotId,
    Guid TrackId, Guid HostOriginInstanceId, Guid HostOperationId, long HostPosition, bool HostIsFavorite, bool LocalIsFavorite, string LocalDeliveryDigest);

/// <summary>Determines which of the two exact reviewed values to accept.</summary>
public enum RegisteredNativeAppConflictChoice { KeepHost = 1, KeepLocal = 2 }

/// <summary>Replays one explicitly reviewed resolution through the original authenticated Registered enrollment.</summary>
public sealed record SubmitRegisteredNativeFavoriteResolution(RegisteredNativeEditAccess Access, Guid ResolutionOperationId,
    RegisteredNativeListenerDelivery Local, RegisteredNativeFavoriteConflict Expected, RegisteredNativeAppConflictChoice Choice);

/// <summary>Compares the durable Host result with the exact request and original author slot to finalize locally.</summary>
public sealed record RegisteredNativeFavoriteResolutionReceipt(Guid ResolutionOperationId, RegisteredNativeFavoriteConflict Expected,
    RegisteredNativeAppConflictChoice Choice, RegisteredNativeListenerReceipt LocalReceipt, bool IsFavorite);

/// <summary>Serializes exact favorited-record review and replay receipts without runtime reflection.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RegisteredNativeFavoriteConflict))]
[JsonSerializable(typeof(SubmitRegisteredNativeFavoriteResolution))]
[JsonSerializable(typeof(RegisteredNativeFavoriteResolutionReceipt))]
public sealed partial class RegisteredNativeFavoriteResolutionJson : JsonSerializerContext
{
    public const string SubmitPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/listener/conflict";
    public static string SubmitPath(Guid library) => $"api/v1/libraries/{library:D}/native-replica-edits/listener/conflict";

    /// <summary>Verifies context and explicitly chosen effect before opening owning persistence.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract binds the original exact scoped local effect and competing Host record.</remarks>
    public static bool Valid(SubmitRegisteredNativeFavoriteResolution? request) =>
        request is { Access.Enrollment: { } scope, Local: { Intent: LibraryRecordIntent.Favorite favorite } local, Expected: { } expected,
                Choice: FavoriteChoice.KeepHost or FavoriteChoice.KeepLocal } &&
        request.ResolutionOperationId != System.Guid.Empty && request.ResolutionOperationId != local.Operation.OperationId &&
        expected.LocalOperation == local.Operation && scope.LibraryId == local.Operation.LibraryId &&
        scope.AgreementId == local.Operation.AgreementId && expected.LocalCatalogId == local.LocalCatalogId &&
        expected.LocalCatalogId == request.Access.LocalCatalogId && expected.SnapshotId == local.SnapshotId && expected.SnapshotId == request.Access.SnapshotId &&
        expected.TrackId == favorite.TrackId && expected.TrackId != System.Guid.Empty && expected.HostOriginInstanceId != System.Guid.Empty &&
        expected.HostOperationId != System.Guid.Empty && expected.HostPosition > request.Access.StartingCheckpoint &&
        expected.HostPosition > 0 && expected.LocalIsFavorite == favorite.IsFavorite &&
        RegisteredNativeListenerJson.Track(local) == expected.TrackId &&
        string.Equals(expected.LocalDeliveryDigest, RegisteredNativeListenerJson.Digest(local), StringComparison.Ordinal);

    /// <summary>Requires the original author proof and correct Host progress for the chosen resolution.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation proves Keep Host without an extra change or a later approved Keep Local result.</remarks>
    public static bool IsReceipt(SubmitRegisteredNativeFavoriteResolution request, RegisteredNativeFavoriteResolutionReceipt? receipt) =>
        Valid(request) && receipt is { LocalReceipt.Record: { } record } && receipt.ResolutionOperationId == request.ResolutionOperationId &&
        receipt.Expected == request.Expected && receipt.Choice == request.Choice && RegisteredNativeListenerJson.IsReceipt(request.Local, receipt.LocalReceipt) &&
        (request.Choice == FavoriteChoice.KeepHost
            ? record.RecordRevision == request.Expected.HostPosition && receipt.IsFavorite == request.Expected.HostIsFavorite
            : record.RecordRevision == record.FeedRevision && record.FeedRevision > request.Expected.HostPosition &&
              receipt.IsFavorite == request.Expected.LocalIsFavorite);

    /// <summary>Fingerprints the complete reviewed proof and decision independently of the original author digest.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories makes exact replay equivocation detectable.</remarks>
    public static string Digest(SubmitRegisteredNativeFavoriteResolution request) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(request, Default.SubmitRegisteredNativeFavoriteResolution)));
}
