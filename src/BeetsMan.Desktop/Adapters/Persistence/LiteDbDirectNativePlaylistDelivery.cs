using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Carries an immutable locally published playlist edition for the authorized listener delivery path.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation separates queued listener delivery from native metadata and peer acknowledgment.</remarks>
internal sealed record NativeDirectPlaylistDelivery(NativeReplicaOperationKey Key, Guid SnapshotId, Guid RecipientInstanceId,
    Guid LocalCatalogId, long ApprovalRevision, string ScopeDigest, long CatalogRevision, PlaylistVersion? Before, PublishedPlaylist Playlist,
    string? PreviousSha256 = null);

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string NativeDirectPlaylistDeliveryCommand = "DirectNativePlaylistDelivery";

    /// <summary>Reads complete local commit groups under current Direct consent without advancing peer progress.</summary>
    internal Task<Outcome<ImmutableArray<NativeDirectPlaylistDelivery>>> ReadDirectNativePlaylistDeliveryAsync(LibraryBatchScope scope,
        Guid authenticatedPeer, long afterCatalogRevision, CancellationToken token) =>
        UseDirectNativePlaylistsAsync<ImmutableArray<NativeDirectPlaylistDelivery>>(scope, true, (owner, agreement) =>
        {
            var recipient = PlaylistRecipient(owner, agreement);
            if (authenticatedPeer != recipient || afterCatalogRevision < 0)
                return NativePlaylistDenied<ImmutableArray<NativeDirectPlaylistDelivery>>();
            var target = scope.NativeDirectCatalog!.Value;
            var published = ImmutableArray.CreateBuilder<NativeDirectPlaylistDelivery>();
            foreach (var row in PendingRecords().Find(Query.EQ("DirectAgreementId", target.AgreementId)).Where(row =>
                RegisteredRevocationText(row, "CommandType", NativeDirectPlaylistDeliveryCommand)))
            {
                token.ThrowIfCancellationRequested();
                if (ReadNativeDirectPlaylistDelivery(row, owner, agreement) is not { } delivery)
                    return new Outcome<ImmutableArray<NativeDirectPlaylistDelivery>>.DependencyFailure("native-playlist-delivery-receipt-unavailable", false);
                if (delivery.CatalogRevision > afterCatalogRevision) published.Add(delivery);
            }
            return new Outcome<ImmutableArray<NativeDirectPlaylistDelivery>>.Success(
                [.. published.OrderBy(item => item.CatalogRevision).ThenBy(item => item.Playlist.Version.PlaylistId)]);
        }, token);

    private Outcome<bool> ApplyNativeDirectPlaylist(SelectedDirectNativeCatalog owner, DirectPeerAgreementState agreement, Guid operation,
        long revision, NativeDirectPlaylistPublication planned)
    {
        var library = owner.Binding.LibraryId;
        var previous = ReadNativePlaylistEdition(library, planned.Version.PlaylistId);
        if (previous?.Version != planned.Before)
            return new Outcome<bool>.Conflict("stale-saved-playlist", previous?.Version.Revision);
        var change = new CatalogFeedChange(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, planned.Version.PlaylistId,
            new ReplicaPlaylist(planned.Name, planned.Version.Revision, [.. planned.Entries.Select(entry =>
                new PlaylistEntryData(entry.EntryId, entry.TrackId, entry.AlbumContextId))]));
        if (!ApplyCatalogChange(library, revision, change))
            return new Outcome<bool>.Conflict("playlist-catalog-scope-mismatch", null);
        var key = new NativeReplicaOperationKey(library, agreement.Transcript.ProposalId, owner.LocalInstanceId, operation);
        var entry = new NativeDirectPlaylistDelivery(key, owner.SnapshotId, PlaylistRecipient(owner, agreement),
            owner.Binding.LocalCatalogId, agreement.Revision, agreement.TermsDigest, revision, planned.Before,
            new(planned.Version, planned.Name, planned.Entries), previous is null ? null : DirectNativePlaylistJson.FingerprintEdition(previous));
        var row = WriteNativeDirectPlaylistDelivery(entry);
        var operations = PendingRecords();
        if (operations.FindById(row["_id"]) is not null)
            return new Outcome<bool>.Conflict("native-playlist-delivery-operation-reused", null);
        operations.Insert(row);
        return operations.FindById(row["_id"]) is { } stored && stored.Equals(row) && ReadLocalPlaylist(library, planned.Version.PlaylistId) is { } observed &&
            observed["PlaylistRevision"].AsInt64 == planned.Version.Revision && observed["SourceRevision"].AsInt64 == revision &&
            RegisteredRevocationText(observed, "Name", planned.Name) && ReadEntries(observed["Entries"].AsArray).SequenceEqual(planned.Entries)
            ? new Outcome<bool>.Success(true) : new Outcome<bool>.DependencyFailure("native-playlist-publication-readback-failed", true);
    }

    private static BsonDocument WriteNativeDirectPlaylistDelivery(NativeDirectPlaylistDelivery delivery) => new()
    {
        ["_id"] = NativePlaylistDeliveryId(delivery.Key, delivery.Playlist.Version.PlaylistId),
        ["CommandType"] = NativeDirectPlaylistDeliveryCommand, ["State"] = "Deliverable",
        ["LibraryId"] = delivery.Key.LibraryId, ["DirectAgreementId"] = delivery.Key.AgreementId,
        ["OriginInstanceId"] = delivery.Key.OriginInstanceId, ["OperationId"] = delivery.Key.OperationId,
        ["Payload"] = new BsonDocument
        {
            ["Version"] = 1, ["SnapshotId"] = delivery.SnapshotId, ["RecipientInstanceId"] = delivery.RecipientInstanceId,
            ["LocalCatalogId"] = delivery.LocalCatalogId, ["ApprovalRevision"] = delivery.ApprovalRevision,
            ["ScopeDigest"] = delivery.ScopeDigest, ["CatalogRevision"] = delivery.CatalogRevision,
            ["PlaylistId"] = delivery.Playlist.Version.PlaylistId, ["PlaylistRevision"] = delivery.Playlist.Version.Revision,
            ["PreviousPlaylistRevision"] = delivery.Before is { } prior ? new BsonValue(prior.Revision) : BsonValue.Null,
            ["PreviousSha256"] = delivery.PreviousSha256 is { } hash ? new BsonValue(hash) : BsonValue.Null,
            ["Name"] = delivery.Playlist.Name, ["Entries"] = WriteEntries(delivery.Playlist.Entries)
        }
    };

    private static NativeDirectPlaylistDelivery? ReadNativeDirectPlaylistDelivery(BsonDocument row, SelectedDirectNativeCatalog owner,
        DirectPeerAgreementState agreement)
    {
        var target = agreement.Transcript.ProposalId;
        var recipient = PlaylistRecipient(owner, agreement);
        if (!NativeBaselineGuid(row["LibraryId"], owner.Binding.LibraryId) || !NativeBaselineGuid(row["DirectAgreementId"], target) ||
            !NativeBaselineGuid(row["OriginInstanceId"], owner.LocalInstanceId) || !row["OperationId"].IsGuid ||
            row["OperationId"].AsGuid == Guid.Empty || !RegisteredRevocationText(row, "State", "Deliverable") || !row["Payload"].IsDocument)
            return null;
        var body = row["Payload"].AsDocument;
        if (body["Version"].AsInt32 != 1 || !NativeBaselineGuid(body["SnapshotId"], owner.SnapshotId) ||
            !NativeBaselineGuid(body["RecipientInstanceId"], recipient) || !NativeBaselineGuid(body["LocalCatalogId"], owner.Binding.LocalCatalogId) ||
            !body["ApprovalRevision"].IsInt64 || body["ApprovalRevision"].AsInt64 != agreement.Revision ||
            !RegisteredRevocationText(body, "ScopeDigest", agreement.TermsDigest) ||
            !body["CatalogRevision"].IsInt64 || body["CatalogRevision"].AsInt64 <= 0 || !body["PlaylistId"].IsGuid ||
            body["PlaylistId"].AsGuid == Guid.Empty || !body["PlaylistRevision"].IsInt64 || !body["Entries"].IsArray || !body["Name"].IsString)
            return null;
        var key = new NativeReplicaOperationKey(owner.Binding.LibraryId, target, owner.LocalInstanceId, row["OperationId"].AsGuid);
        var id = body["PlaylistId"].AsGuid;
        var old = body["PreviousPlaylistRevision"];
        var priorDigest = body["PreviousSha256"].IsString ? body["PreviousSha256"].AsString : null;
        var revision = body["PlaylistRevision"].AsInt64;
        var entries = ReadEntries(body["Entries"].AsArray);
        return RegisteredRevocationText(row, "_id", NativePlaylistDeliveryId(key, id)) && ValidLocalPlaylist(body["Name"].AsString, entries) &&
            (old.IsNull && revision == 1 && priorDigest is null ||
             old.IsInt64 && old.AsInt64 > 0 && revision > 1 && old.AsInt64 == revision - 1 && priorDigest is not null && IsNativeDigest(priorDigest))
            ? new(key, owner.SnapshotId, recipient, owner.Binding.LocalCatalogId, agreement.Revision, agreement.TermsDigest,
                body["CatalogRevision"].AsInt64, old.IsNull ? null : new(id, old.AsInt64), new(new(id, revision), body["Name"].AsString, entries), priorDigest)
            : null;
    }

    private PublishedPlaylist? ReadNativePlaylistEdition(Guid library, Guid id) =>
        ReadLocalPlaylist(library, id) is not { } row ? null :
            new(new(id, row["PlaylistRevision"].AsInt64), row["Name"].AsString, ReadEntries(row["Entries"].AsArray));

    private static Guid PlaylistRecipient(SelectedDirectNativeCatalog owner, DirectPeerAgreementState agreement) =>
        agreement.Transcript.Initiator.InstanceId == owner.LocalInstanceId
            ? agreement.Transcript.Responder.InstanceId : agreement.Transcript.Initiator.InstanceId;

    private static string NativePlaylistDeliveryId(NativeReplicaOperationKey key, Guid playlist) =>
        $"direct-native-playlist/{key.LibraryId:N}/{key.AgreementId:N}/{key.OriginInstanceId:N}/{key.OperationId:N}/{playlist:N}";
}
