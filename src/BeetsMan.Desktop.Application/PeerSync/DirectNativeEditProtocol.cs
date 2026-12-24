using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Identifies the current admitted baseline and the authenticated direction of one native edit feed.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-durable-reconciliation bind every position to the exact consent and two endpoints.</remarks>
public sealed record DirectNativeEditScope(Guid LibraryId, Guid AgreementId, Guid BaselineSnapshotId, Guid AuthorInstanceId,
    Guid RecipientInstanceId, long AgreementRevision, string ScopeDigest)
{
    /// <summary>Checks the complete scope before looking up any local native or delivery state.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract refuses incomplete or self-directed feed scope.</remarks>
    public bool IsValid() => LibraryId != Guid.Empty && AgreementId != Guid.Empty && BaselineSnapshotId != Guid.Empty &&
        AuthorInstanceId != Guid.Empty && RecipientInstanceId != Guid.Empty && AuthorInstanceId != RecipientInstanceId &&
        AgreementRevision > 0 && ScopeDigest is { Length: 64 } && ScopeDigest.All(char.IsAsciiHexDigit);
}

/// <summary>Requests one exact author position within the current admitted replica baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation does not coalesce or skip missing positions.</remarks>
public sealed record DirectNativeEditPull(DirectNativeEditScope Scope, long Position);

/// <summary>Carries the exact authored approval and its independent readback, with stable Album references when applicable.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract preserves the author proof separately from recipient-specific native identities.</remarks>
public sealed record DirectNativeEditFrame(DirectNativeEditScope Scope, NativeEditDelivery Delivery,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? BeforeAlbumContextId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? AcceptedAlbumContextId = null);

/// <summary>Returns only a durably accepted recipient acknowledgment for the exact original authored effect.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation ties the original approval to the actual recipient revision and baseline.</remarks>
public sealed record DirectNativeEditAck(DirectNativeEditScope Scope, NativeEditDeliveryAcknowledgment Acknowledgment);

/// <summary>Reports the immutable starting baseline position, current local cursor and exact last accepted edit.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and ac-durable-reconciliation distinguish baseline inheritance from an actual acknowledged operation.</remarks>
public sealed record DirectNativeEditReceiveProgress(DirectNativeEditScope Scope, long StartingPosition, long ThroughPosition,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DirectNativeEditAck? LatestAcknowledgment,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DirectNativeSupersession? LatestSupersession = null);

/// <summary>Encodes the scoped native edit envelopes without runtime reflection.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract retains compatible, typed envelopes for self-contained packages.</remarks>
[JsonSerializable(typeof(DirectNativeEditScope))]
[JsonSerializable(typeof(DirectNativeEditPull))]
[JsonSerializable(typeof(DirectNativeEditFrame))]
[JsonSerializable(typeof(DirectNativeEditAck))]
[JsonSerializable(typeof(DirectNativeEditReceiveProgress))]
public sealed partial class DirectNativeEditJson : JsonSerializerContext
{
    /// <summary>Hashes the complete immutable authored frame including its baseline and stable Album references.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation detects scope, position, approval or Album changes on replay.</remarks>
    public static string Fingerprint(DirectNativeEditFrame frame) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(frame, Default.DirectNativeEditFrame)));
}
