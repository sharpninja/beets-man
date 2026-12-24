using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore
{
    private const string RegisteredNativePlaylistReceiptType = "RegisteredNativePlaylist";
    private const string RegisteredNativePlaylistFeedProof = "NativePlaylistPublication";

    /// <summary>Accepts a whole locally approved app-owned playlist group at its original author position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation publishes accepted editions, receipt and a single Host checkpoint transaction.</remarks>
    Task<HostOutcome<RegisteredNativePlaylistReceipt>> IHostRegisteredNativeEditStore.SubmitRegisteredNativePlaylistAsync(Guid library, AuthenticatedHostInstance caller,
        SubmitRegisteredNativePlaylist submission, CancellationToken token) =>
        ExecuteAsync<RegisteredNativePlaylistReceipt>(_ => AcceptRegisteredNativePlaylist(library, caller, submission), token);

    private HostOutcome<RegisteredNativePlaylistReceipt> AcceptRegisteredNativePlaylist(Guid library, AuthenticatedHostInstance caller,
        SubmitRegisteredNativePlaylist submission)
    {
        if (submission is not { Access: { Enrollment: { } enrollment } access, Delivery: { } delivery } ||
            !RegisteredNativePlaylistProtocol.IsValid(delivery) || caller.LibraryId != library || enrollment.LibraryId != library ||
            delivery.Author != new RegisteredNativePlaylistScope(library, enrollment.AgreementId, access.SnapshotId, access.LocalCatalogId,
                caller.InstanceId, enrollment.AgreementRevision, enrollment.ScopeDigest))
            return new HostOutcome<RegisteredNativePlaylistReceipt>.Rejected("registered-native-playlist-submission-invalid");

        var authorized = CheckRegisteredNativeEditAccess(access, caller);
        if (authorized is not HostOutcome<bool>.Success)
            return authorized.PropagateFailure<RegisteredNativePlaylistReceipt>();
        var pin = ReadNativeBaselinePin(enrollment, access.SnapshotId, caller);
        if (pin is not HostOutcome<HostNativeBaselinePin?>.Success { Value.Scope.OriginInstanceId: var host } || host != delivery.HostInstanceId)
            return new HostOutcome<RegisteredNativePlaylistReceipt>.Forbidden();

        var operation = new HostOperationKey(caller.InstanceId, delivery.Operation.OperationId);
        var savedReceipts = database.GetCollection<BsonDocument>("operation_receipts");
        var id = OperationId(operation);
        if (savedReceipts.FindById(id) is { } replay)
        {
            var recorded = ReadRegisteredPlaylistReceipt(replay);
            return recorded is { Resolution: null } && RegisteredNativePlaylistProtocol.IsReceipt(delivery, recorded.Receipt)
                ? new HostOutcome<RegisteredNativePlaylistReceipt>.Success(recorded.Receipt)
                : new HostOutcome<RegisteredNativePlaylistReceipt>.Rejected("registered-native-playlist-operation-reused", Conflict: true);
        }

        var authored = savedReceipts.Find(Query.And(Query.EQ("LibraryId", library), Query.EQ("OriginInstanceId", caller.InstanceId)))
            .Where(row => row["AgreementId"].IsGuid && row["AgreementId"].AsGuid == enrollment.AgreementId && row["Receipt"].IsDocument &&
                Text(row["Receipt"].AsDocument, "Type") == RegisteredNativePlaylistReceiptType)
            .Select(ReadRegisteredPlaylistReceipt).ToArray();
        if (authored.Any(item => item is null || item.Delivery.Author != delivery.Author || item.Delivery.HostInstanceId != delivery.HostInstanceId) ||
            authored.Select(item => item!.Receipt.AuthorPosition).Order().Where((position, index) => position != index + 1L).Any())
            return new HostOutcome<RegisteredNativePlaylistReceipt>.Unavailable("registered-native-playlist-author-position-unavailable");
        if (delivery.AuthorPosition != authored.LongLength + 1)
            return new HostOutcome<RegisteredNativePlaylistReceipt>.Rejected("registered-native-playlist-author-position-changed",
                authored.LongLength, Conflict: true);

        var table = database.GetCollection<BsonDocument>("saved_playlists");
        var changed = new BsonArray();
        foreach (var update in delivery.Changes)
        {
            var edition = update.Accepted;
            var existing = table.FindById(edition.PlaylistId);
            if (existing is not null && (!existing["LibraryId"].IsGuid || existing["LibraryId"].AsGuid != library))
                return new HostOutcome<RegisteredNativePlaylistReceipt>.Rejected("registered-native-playlist-owner-changed", Conflict: true);
            var previous = existing is null ? null : ReadPlaylist(existing);
            if (previous is null ? edition.Revision != 1 || update.PreviousDigest is not null :
                edition.Revision != previous.Revision + 1 || update.PreviousDigest != RegisteredNativePlaylistProtocol.Digest(RegisteredHostEdition(previous)))
                return new HostOutcome<RegisteredNativePlaylistReceipt>.Rejected("stale-saved-playlist", previous?.Revision, Conflict: true);
            if (edition.Entries.Any(entry => ReadRegisteredHostNativeMapping(library, NativeEntityKind.Item, entry.TrackId) is null ||
                entry.AlbumContextId is { } album && ReadRegisteredHostNativeMapping(library, NativeEntityKind.Album, album) is null))
                return new HostOutcome<RegisteredNativePlaylistReceipt>.Rejected("native-playlist-occurrence-unavailable", Conflict: true);
            var written = WritePlaylist(new(library, edition.PlaylistId, edition.Revision, edition.Name, [.. edition.Entries]));
            table.Upsert(written);
            if (table.FindById(written["_id"]) is not { } observed || !observed.Equals(written))
                return new HostOutcome<RegisteredNativePlaylistReceipt>.Unavailable("registered-native-playlist-readback-unavailable");
            changed.Add(FeedUpsert("Playlist", written));
        }

        var head = ReadFeedHead(database, library);
        var current = head["CurrentRevision"].AsInt64;
        if (current < 0 || current == long.MaxValue)
            return new HostOutcome<RegisteredNativePlaylistReceipt>.Unavailable("registered-native-playlist-host-position-unavailable");
        var receipt = new RegisteredNativePlaylistReceipt(delivery.Operation, delivery.AuthorPosition, current + 1,
            RegisteredNativePlaylistProtocol.Digest(delivery));
        var publication = new RegisteredNativePlaylistPublication(delivery, receipt);
        var payload = JsonSerializer.Serialize(publication, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistPublication);

        AppendFeed(database, head, receipt.HostPosition, operation, changed);
        var revisions = database.GetCollection<BsonDocument>("revision_changes");
        var revision = revisions.FindById(FeedId(library, receipt.HostPosition));
        revision[RegisteredNativePlaylistFeedProof] = payload;
        if (!revisions.Update(revision))
            return new HostOutcome<RegisteredNativePlaylistReceipt>.Unavailable("registered-native-playlist-publication-unavailable");

        savedReceipts.Insert(new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = library, ["AgreementId"] = enrollment.AgreementId, ["OriginInstanceId"] = caller.InstanceId,
            ["OperationId"] = operation.OperationId, ["IntentFingerprint"] = receipt.SourceDigest,
            ["Receipt"] = new BsonDocument { ["Type"] = RegisteredNativePlaylistReceiptType, ["Version"] = 1, ["Result"] = payload }
        });
        return new HostOutcome<RegisteredNativePlaylistReceipt>.Success(receipt);
    }

    private static RegisteredNativePlaylistEdition RegisteredHostEdition(SavedHostPlaylist playlist) =>
        new(playlist.PlaylistId, playlist.Revision, playlist.Name, [.. playlist.Entries]);

    private static RegisteredNativePlaylistPublication? ReadRegisteredPlaylistReceipt(BsonDocument row)
    {
        if (!row["Receipt"].IsDocument || row["Receipt"].AsDocument is not { } receipt || Text(receipt, "Type") != RegisteredNativePlaylistReceiptType ||
            !receipt["Version"].IsInt32 || receipt["Version"].AsInt32 != 1 || Text(receipt, "Result") is not { } body)
            return null;
        var decoded = ReadRegisteredNativeEditJson(body, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistPublication);
        return decoded is { Delivery: { } delivery, Receipt: { } accepted } && RegisteredNativePlaylistProtocol.IsPublication(decoded) &&
            MatchesRegisteredPlaylistOperation(row, accepted) && row["AgreementId"].IsGuid && row["AgreementId"].AsGuid == delivery.Author.AgreementId &&
            Text(row, "IntentFingerprint") == accepted.SourceDigest &&
            Text(row, "_id") == OperationId(new(accepted.Operation.OriginInstanceId, accepted.Operation.OperationId)) ? decoded : null;
    }

    /// <summary>Reopens the authenticated typed proof and verifies that the generic Host feed projects the identical ordered editions.</summary>
    /// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate keeps existing generic playlist readers compatible while native receivers verify original approval.</remarks>
    private static RegisteredNativePlaylistPublication? ReadRegisteredPlaylistFeed(BsonDocument row, Guid library, long position)
    {
        if (Text(row, RegisteredNativePlaylistFeedProof) is not { } body || !row["Changes"].IsArray)
            return null;
        var decoded = ReadRegisteredNativeEditJson(body, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistPublication);
        if (decoded is not { Delivery: { } delivery, Receipt: { } receipt } || !RegisteredNativePlaylistProtocol.IsPublication(decoded) ||
            receipt.Operation.LibraryId != library || receipt.HostPosition != position ||
            decoded.Resolution?.Result.Choice == RegisteredNativeAppConflictChoice.KeepHost ||
            !MatchesRegisteredPlaylistOperation(row, receipt, decoded.Resolution?.Request.DecisionId))
            return null;
        var accepted = decoded.Resolution?.Result.Published ?? delivery.Changes;
        if (row["Changes"].AsArray.Count != accepted.Length)
            return null;
        foreach (var (effect, change) in row["Changes"].AsArray.Zip(accepted))
        {
            var edition = change.Accepted;
            var expected = FeedUpsert("Playlist", WritePlaylist(new(library, edition.PlaylistId, edition.Revision, edition.Name, [.. edition.Entries])));
            if (!expected.Equals(effect))
                return null;
        }
        return decoded;
    }

    private static bool MatchesRegisteredPlaylistOperation(BsonDocument row, RegisteredNativePlaylistReceipt receipt, Guid? decision = null) =>
        row["LibraryId"].IsGuid && row["LibraryId"].AsGuid == receipt.Operation.LibraryId &&
        row["OriginInstanceId"].IsGuid && row["OriginInstanceId"].AsGuid == receipt.Operation.OriginInstanceId &&
        row["OperationId"].IsGuid && row["OperationId"].AsGuid == (decision ?? receipt.Operation.OperationId);
}
