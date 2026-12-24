using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies a selected Registered local playlist workspace independently of any Direct target.</summary>
/// <remarks>2026-12-05: FR-PLAYER-001#ac-queue-autosave and FR-LIBRARYREPLICA-001#ac-mutual-enrollment persist the complete approved scope on a backed queue.</remarks>
public readonly record struct RegisteredNativePlaylistScope(Guid LibraryId, Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId,
    Guid OriginInstanceId, long AgreementRevision, string ScopeDigest)
{
    public bool IsValid() => LibraryId != Guid.Empty && AgreementId != Guid.Empty && SnapshotId != Guid.Empty &&
        LocalCatalogId != Guid.Empty && OriginInstanceId != Guid.Empty && AgreementRevision > 0 &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(ScopeDigest);
}

/// <summary>Retains an exact saved edition and the expected hash of the edition it replaces.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities keeps the name and ordered stable Item and optional Album occurrence identities together.</remarks>
public sealed record RegisteredNativePlaylistEdition(Guid PlaylistId, long Revision, string Name, PlaylistEntryData[] Entries);
public sealed record RegisteredNativePlaylistChange(RegisteredNativePlaylistEdition Accepted, string? PreviousDigest);

/// <summary>Carries the complete locally committed playlist group for one approved operation.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review and ac-durable-reconciliation deliver a whole reviewed app effect through its own ordered author lane.</remarks>
public sealed record RegisteredNativePlaylistDelivery(int Version, NativeReplicaOperationKey Operation, RegisteredNativePlaylistScope Author,
    Guid HostInstanceId, long AuthorPosition, RegisteredNativePlaylistChange[] Changes);
public sealed record SubmitRegisteredNativePlaylist(RegisteredNativeEditAccess Access, RegisteredNativePlaylistDelivery Delivery);
public sealed record RegisteredNativePlaylistReceipt(NativeReplicaOperationKey Operation, long AuthorPosition, long HostPosition, string SourceDigest);
public sealed record RegisteredNativePlaylistPublication(RegisteredNativePlaylistDelivery Delivery, RegisteredNativePlaylistReceipt Receipt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativePlaylistResolution? Resolution = null);
public sealed record RegisteredNativePlaylistResolution(ResolveRegisteredNativePlaylistCompetition Request, RegisteredNativePlaylistSettlement Result);

/// <summary>Validates immutable original operations and exact Host acknowledgments.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract bounds ordered app effects independently of the Host feed cursor.</remarks>
public static class RegisteredNativePlaylistProtocol
{
    public const string SubmitPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/playlists";
    public static string SubmitPath(Guid library) => $"api/v1/libraries/{library:D}/native-replica-edits/playlists";

    public static bool IsValid(RegisteredNativePlaylistDelivery? delivery) =>
        delivery is { Version: 1, Operation: { } operation, AuthorPosition: > 0, Changes.Length: > 0 } && delivery.Author.IsValid() &&
        operation.LibraryId == delivery.Author.LibraryId && operation.AgreementId == delivery.Author.AgreementId &&
        operation.OriginInstanceId == delivery.Author.OriginInstanceId && operation.OperationId != Guid.Empty &&
        delivery.HostInstanceId != Guid.Empty && delivery.HostInstanceId != operation.OriginInstanceId &&
        delivery.Changes.All(change => change is { Accepted: { } edition } && ValidEdition(edition) &&
            (edition.Revision == 1 ? change.PreviousDigest is null : NativeReplicaEnrollmentProtocol.IsScopeDigest(change.PreviousDigest))) &&
        delivery.Changes.Select(change => change.Accepted.PlaylistId).Distinct().Count() == delivery.Changes.Length;

    public static bool ValidEdition(RegisteredNativePlaylistEdition? edition) =>
        edition is { Revision: > 0, Entries: not null } && edition.PlaylistId != Guid.Empty && !string.IsNullOrWhiteSpace(edition.Name) &&
        edition.Entries.All(entry => entry is not null && entry.EntryId != Guid.Empty && entry.TrackId != Guid.Empty && entry.AlbumContextId != Guid.Empty) &&
        edition.Entries.Select(entry => entry.EntryId).Distinct().Count() == edition.Entries.Length;

    public static bool IsReceipt(RegisteredNativePlaylistDelivery delivery, RegisteredNativePlaylistReceipt? receipt) =>
        IsValid(delivery) && receipt is { HostPosition: > 0 } && receipt.Operation == delivery.Operation &&
        receipt.AuthorPosition == delivery.AuthorPosition && receipt.SourceDigest == Digest(delivery);

    public static bool IsPublication(RegisteredNativePlaylistPublication? publication) =>
        publication is { Delivery: { } delivery, Receipt: { } receipt } && IsReceipt(delivery, receipt) &&
        (publication.Resolution is null || publication.Resolution is { Request: { } request, Result: { } result } &&
            RegisteredNativePlaylistConflictProtocol.IsSettlement(request, result) && result.OriginalReceipt == receipt &&
            string.Equals(Digest(request.Original), receipt.SourceDigest, StringComparison.Ordinal));

    public static string Digest(RegisteredNativePlaylistDelivery delivery) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(delivery, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistDelivery)));

    public static string Digest(RegisteredNativePlaylistEdition edition) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(edition, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistEdition)));
}

/// <summary>Serializes exact Registered playlist records without reflection in trimmed deployments.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RegisteredNativePlaylistDelivery))]
[JsonSerializable(typeof(RegisteredNativePlaylistReceipt))]
[JsonSerializable(typeof(RegisteredNativePlaylistPublication))]
[JsonSerializable(typeof(SubmitRegisteredNativePlaylist))]
[JsonSerializable(typeof(RegisteredNativePlaylistEdition))]
public sealed partial class RegisteredNativePlaylistJson : JsonSerializerContext;
