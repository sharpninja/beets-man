using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies the exact current native Item observed by the owning catalog.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating and TR-RECORDS-ARCH-001#ac-litedb-repositories preserve the native identity across the rating operation.</remarks>
public sealed record NativeTrackRatingTarget(Guid LibraryId, Guid LocalCatalogId, Guid StableTrackId, long NativeKey,
    string NativeIdentityDigest)
{
    /// <summary>Validates the complete scoped native identity before looking up any accepted value.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories rejects incomplete cross-catalog identities.</remarks>
    public bool IsValid() => LibraryId != Guid.Empty && LocalCatalogId != Guid.Empty && StableTrackId != Guid.Empty &&
        NativeKey > 0 && NativeIdentityDigest is { Length: 64 } && NativeIdentityDigest.All(char.IsAsciiHexDigit);
}

/// <summary>Requests an accepted native star rating or an explicit clear at a checked native Item revision.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating retains the requested value, scope, expected revision and original operation identity.</remarks>
public sealed record NativeTrackRatingMutation(NativeTrackRatingTarget Target, Guid OriginInstanceId, Guid OperationId,
    long ExpectedTrackRevision, [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? Rating)
{
    /// <summary>Validates a repeatable rating intent without resolving the current mapped revision.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating admits ratings one through five and explicit clears.</remarks>
    public bool IsValid() => Target is not null && Target.IsValid() && OriginInstanceId != Guid.Empty && OperationId != Guid.Empty &&
        ExpectedTrackRevision > 0 && Rating is not (< 1 or > 5);
}

/// <summary>Retains a committed rating or an explicit clear and the native revision accepted with it.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories distinguishes a committed null from an absent accepted row.</remarks>
public sealed record NativeAcceptedTrackRating([property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? Rating,
    long AcceptedTrackRevision)
{
    /// <summary>Validates a stored or received accepted rating value and positive revision.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories protects typed rating rows and feed payloads.</remarks>
    public bool IsValid() => AcceptedTrackRevision > 0 && Rating is not (< 1 or > 5);
}

/// <summary>Returns the exact native Item revision and its accepted app-owned rating, if present.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating reads current native identity and the latest accepted state after restart.</remarks>
public sealed record NativeTrackRatingSnapshot(NativeTrackRatingTarget Target, long CurrentTrackRevision, NativeAcceptedTrackRating? Accepted);

/// <summary>Returns one original accepted rating operation with its owning effect and any registered host feed position.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories requires replay to return the original receipt while reads see the latest value.</remarks>
public sealed record NativeTrackRatingReceipt(NativeTrackRatingTarget Target, Guid OriginInstanceId, Guid OperationId,
    NativeAcceptedTrackRating Accepted, long? HostFeedRevision);

/// <summary>Carries one accepted rating in the authenticated feed for a stable track identity.</summary>
/// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate and TR-RECORDS-ARCH-001#ac-litedb-repositories permit the replica to resolve its own native Item.</remarks>
public sealed record ReplicaNativeTrackRating([property: JsonRequired] NativeAcceptedTrackRating Accepted) : CatalogReplicaEntity;
