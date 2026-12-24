using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore
{
    private const string PlaylistCompetitionReview = "RegisteredNativePlaylistCompetitionReview";

    /// <summary>Persists the actual Host readback presented for approval against the original outstanding author position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation prevents review substitution between matching playlist IDs.</remarks>
    Task<HostOutcome<RegisteredNativePlaylistCompetition>> IHostRegisteredNativeEditStore.ReadRegisteredPlaylistCompetitionAsync(Guid library,
        AuthenticatedHostInstance caller, ReadRegisteredNativePlaylistConflict request, CancellationToken token) =>
        ExecuteAsync<RegisteredNativePlaylistCompetition>(_ =>
        {
            var approved = CheckRegisteredPlaylistCompetitionAccess(library, caller, request.Access, request.Original);
            if (approved is not HostOutcome<bool>.Success)
                return approved.PropagateFailure<RegisteredNativePlaylistCompetition>();
            var original = request.Original;
            var operations = database.GetCollection<BsonDocument>("operation_receipts");
            if (!CanSettleRegisteredPlaylistAuthor(original, operations) || ReadPlaylistCompetitor(original) is not { } competition)
                return new HostOutcome<RegisteredNativePlaylistCompetition>.Rejected("registered-native-playlist-conflict-unavailable", Conflict: true);

            var payload = JsonSerializer.Serialize(competition, RegisteredNativePlaylistConflictJson.Default.RegisteredNativePlaylistCompetition);
            var id = RegisteredPlaylistReviewId(original, payload);
            if (operations.FindById(id) is { } existing)
                return Text(existing, "Result") == payload && Text(existing, "Type") == PlaylistCompetitionReview
                    ? new HostOutcome<RegisteredNativePlaylistCompetition>.Success(competition)
                    : new HostOutcome<RegisteredNativePlaylistCompetition>.Unavailable("registered-native-playlist-review-readback-unavailable");
            operations.Insert(new BsonDocument
            {
                ["_id"] = id, ["LibraryId"] = library, ["AgreementId"] = original.Author.AgreementId,
                ["OriginInstanceId"] = caller.InstanceId, ["OperationId"] = original.Operation.OperationId,
                ["IntentFingerprint"] = competition.OriginalDigest, ["Type"] = PlaylistCompetitionReview,
                ["Version"] = 1, ["Result"] = payload
            });
            return new HostOutcome<RegisteredNativePlaylistCompetition>.Success(competition);
        }, token);

    /// <summary>Resolves the exact reviewed Host values, advancing author order once for either explicit choice.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation decides prior application before retrying and emits at most one newly accepted group.</remarks>
    Task<HostOutcome<RegisteredNativePlaylistSettlement>> IHostRegisteredNativeEditStore.SettleRegisteredPlaylistCompetitionAsync(Guid library,
        AuthenticatedHostInstance caller, ResolveRegisteredNativePlaylistCompetition request, CancellationToken token) =>
        ExecuteAsync<RegisteredNativePlaylistSettlement>(_ => SettleRegisteredPlaylistCompetition(library, caller, request), token);

    private HostOutcome<RegisteredNativePlaylistSettlement> SettleRegisteredPlaylistCompetition(Guid library,
        AuthenticatedHostInstance caller, ResolveRegisteredNativePlaylistCompetition request)
    {
        if (!RegisteredNativePlaylistConflictProtocol.IsRequest(request))
            return new HostOutcome<RegisteredNativePlaylistSettlement>.Rejected("registered-native-playlist-resolution-invalid");
        var approved = CheckRegisteredPlaylistCompetitionAccess(library, caller, request.Access, request.Original);
        if (approved is not HostOutcome<bool>.Success)
            return approved.PropagateFailure<RegisteredNativePlaylistSettlement>();

        var original = request.Original;
        var key = new HostOperationKey(caller.InstanceId, original.Operation.OperationId);
        var operations = database.GetCollection<BsonDocument>("operation_receipts");
        var id = OperationId(key);
        if (operations.FindById(id) is { } previous)
            return ReadRegisteredPlaylistReceipt(previous) is { Resolution.Result: { } result } &&
                RegisteredNativePlaylistConflictProtocol.IsSettlement(request, result)
                ? new HostOutcome<RegisteredNativePlaylistSettlement>.Success(result)
                : new HostOutcome<RegisteredNativePlaylistSettlement>.Rejected("registered-native-playlist-resolution-operation-reused", Conflict: true);
        if (!CanSettleRegisteredPlaylistAuthor(original, operations))
            return new HostOutcome<RegisteredNativePlaylistSettlement>.Rejected("registered-native-playlist-author-position-changed", Conflict: true);

        var checkedReview = JsonSerializer.Serialize(request.Review, RegisteredNativePlaylistConflictJson.Default.RegisteredNativePlaylistCompetition);
        var review = operations.FindById(RegisteredPlaylistReviewId(original, checkedReview));
        if (review is null || Text(review, "Type") != PlaylistCompetitionReview || Text(review, "Result") != checkedReview ||
            Text(review, "IntentFingerprint") != request.Review.OriginalDigest || ReadPlaylistCompetitor(original) is not { } current ||
            !RegisteredNativePlaylistConflictProtocol.SameEditions(current.Host, request.Review.Host))
            return new HostOutcome<RegisteredNativePlaylistSettlement>.Rejected("registered-native-playlist-review-changed", Conflict: true);

        var decisionKey = new HostOperationKey(caller.InstanceId, request.DecisionId);
        var decisionId = OperationId(decisionKey);
        if (operations.FindById(decisionId) is not null)
            return new HostOutcome<RegisteredNativePlaylistSettlement>.Rejected("registered-native-playlist-resolution-operation-reused", Conflict: true);
        var keepHost = request.Choice == RegisteredNativeAppConflictChoice.KeepHost;
        if (!keepHost && (current.HostPosition == long.MaxValue || current.Host.Any(incumbent => incumbent.Edition?.Revision == long.MaxValue)))
            return new HostOutcome<RegisteredNativePlaylistSettlement>.Unavailable("registered-native-playlist-host-revision-unavailable");
        RegisteredNativePlaylistChange[] published = keepHost ? [] : [.. request.Local.Zip(current.Host).Select(pair =>
        {
            var accepted = pair.First.Edition! with { Revision = (pair.Second.Edition?.Revision ?? 0) + 1 };
            return new RegisteredNativePlaylistChange(accepted, pair.Second.Edition is { } before ? RegisteredNativePlaylistProtocol.Digest(before) : null);
        })];
        if (published.Any(change => change.Accepted.Entries.Any(entry => ReadRegisteredHostNativeMapping(library, NativeEntityKind.Item, entry.TrackId) is null ||
                entry.AlbumContextId is { } album && ReadRegisteredHostNativeMapping(library, NativeEntityKind.Album, album) is null)))
            return new HostOutcome<RegisteredNativePlaylistSettlement>.Rejected("native-playlist-occurrence-unavailable", Conflict: true);

        var receipt = new RegisteredNativePlaylistReceipt(original.Operation, original.AuthorPosition,
            keepHost ? request.Review.HostPosition : current.HostPosition + 1, request.Review.OriginalDigest);
        RegisteredPlaylistIncumbent[] accepted = keepHost ? current.Host :
            [.. published.Select(change => new RegisteredPlaylistIncumbent(change.Accepted.PlaylistId, change.Accepted))];
        var settlement = new RegisteredNativePlaylistSettlement(receipt, request.DecisionId, request.Choice,
            RegisteredNativePlaylistConflictProtocol.Fingerprint(request), request.Review.HostPosition, accepted, published);
        if (!RegisteredNativePlaylistConflictProtocol.IsSettlement(request, settlement))
            return new HostOutcome<RegisteredNativePlaylistSettlement>.Unavailable("registered-native-playlist-settlement-invalid");

        var publication = new RegisteredNativePlaylistPublication(original, receipt, new(request, settlement));
        var payload = JsonSerializer.Serialize(publication, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistPublication);
        if (!keepHost && !WriteRegisteredPlaylistSettlementFeed(library, decisionKey, receipt.HostPosition, published, payload))
            return new HostOutcome<RegisteredNativePlaylistSettlement>.Unavailable("registered-native-playlist-settlement-readback-unavailable");
        operations.Insert(new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = library, ["AgreementId"] = original.Author.AgreementId, ["OriginInstanceId"] = caller.InstanceId,
            ["OperationId"] = original.Operation.OperationId, ["IntentFingerprint"] = receipt.SourceDigest,
            ["Receipt"] = new BsonDocument { ["Type"] = RegisteredNativePlaylistReceiptType, ["Version"] = 1, ["Result"] = payload }
        });
        operations.Insert(new BsonDocument
        {
            ["_id"] = decisionId, ["LibraryId"] = library, ["AgreementId"] = original.Author.AgreementId, ["OriginInstanceId"] = caller.InstanceId,
            ["OperationId"] = request.DecisionId, ["IntentFingerprint"] = settlement.DecisionDigest,
            ["Receipt"] = new BsonDocument { ["Type"] = "RegisteredNativePlaylistDecision", ["Version"] = 1, ["Result"] = payload }
        });
        return operations.FindById(id) is { } written && ReadRegisteredPlaylistReceipt(written) is { Resolution.Result: { } verified } &&
            RegisteredNativePlaylistConflictProtocol.IsSettlement(request, verified)
            ? new HostOutcome<RegisteredNativePlaylistSettlement>.Success(verified)
            : new HostOutcome<RegisteredNativePlaylistSettlement>.Unavailable("registered-native-playlist-settlement-readback-unavailable");
    }

    private HostOutcome<bool> CheckRegisteredPlaylistCompetitionAccess(Guid library, AuthenticatedHostInstance caller,
        RegisteredNativeEditAccess access, RegisteredNativePlaylistDelivery original)
    {
        if (access is not { Enrollment: { } terms } || !RegisteredNativePlaylistProtocol.IsValid(original) || caller.LibraryId != library ||
            terms.LibraryId != library || original.Author != new RegisteredNativePlaylistScope(library, terms.AgreementId, access.SnapshotId,
                access.LocalCatalogId, caller.InstanceId, terms.AgreementRevision, terms.ScopeDigest))
            return new HostOutcome<bool>.Forbidden();
        var approved = CheckRegisteredNativeEditAccess(access, caller);
        if (approved is not HostOutcome<bool>.Success)
            return approved;
        return ReadNativeBaselinePin(terms, access.SnapshotId, caller) is HostOutcome<HostNativeBaselinePin?>.Success { Value.Scope.OriginInstanceId: var host } &&
            host == original.HostInstanceId ? new HostOutcome<bool>.Success(true) : new HostOutcome<bool>.Forbidden();
    }

    private bool CanSettleRegisteredPlaylistAuthor(RegisteredNativePlaylistDelivery original, ILiteCollection<BsonDocument> operations)
    {
        if (operations.FindById(OperationId(new(original.Operation.OriginInstanceId, original.Operation.OperationId))) is not null)
            return false;
        var author = original.Author;
        var positions = operations.Find(Query.And(Query.EQ("LibraryId", author.LibraryId), Query.EQ("OriginInstanceId", author.OriginInstanceId)))
            .Where(row => row["AgreementId"].IsGuid && row["AgreementId"].AsGuid == author.AgreementId && row["Receipt"].IsDocument &&
                Text(row["Receipt"].AsDocument, "Type") == RegisteredNativePlaylistReceiptType).Select(ReadRegisteredPlaylistReceipt).ToArray();
        return positions.LongLength + 1 == original.AuthorPosition && positions.All(position => position?.Delivery.Author == author) &&
            positions.Select(position => position!.Receipt.AuthorPosition).Order().Where((position, index) => position != index + 1L).Any() == false;
    }

    private RegisteredNativePlaylistCompetition? ReadPlaylistCompetitor(RegisteredNativePlaylistDelivery original)
    {
        var library = original.Operation.LibraryId;
        var playlists = database.GetCollection<BsonDocument>("saved_playlists");
        var editions = new List<RegisteredPlaylistIncumbent>();
        foreach (var change in original.Changes)
        {
            var id = change.Accepted.PlaylistId;
            var row = playlists.FindById(id);
            if (row is not null && (!row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != library))
                return null;
            editions.Add(new(id, row is null ? null : RegisteredHostEdition(ReadPlaylist(row))));
        }
        var position = ReadFeedHead(database, library)["CurrentRevision"].AsInt64;
        var review = new RegisteredNativePlaylistCompetition(original.Operation, original.AuthorPosition, RegisteredNativePlaylistProtocol.Digest(original),
            position, editions.ToArray());
        return RegisteredNativePlaylistConflictProtocol.IsReview(original, review) ? review : null;
    }

    private bool WriteRegisteredPlaylistSettlementFeed(Guid library, HostOperationKey author, long position,
        RegisteredNativePlaylistChange[] accepted, string payload, string proofField = RegisteredNativePlaylistFeedProof)
    {
        var playlists = database.GetCollection<BsonDocument>("saved_playlists");
        var effects = new BsonArray();
        foreach (var change in accepted)
        {
            var edition = change.Accepted;
            var row = WritePlaylist(new(library, edition.PlaylistId, edition.Revision, edition.Name, [.. edition.Entries]));
            playlists.Upsert(row);
            if (playlists.FindById(row["_id"]) is not { } saved || !saved.Equals(row))
                return false;
            effects.Add(FeedUpsert("Playlist", row));
        }
        AppendFeed(database, ReadFeedHead(database, library), position, author, effects);
        var revisions = database.GetCollection<BsonDocument>("revision_changes");
        var feed = revisions.FindById(FeedId(library, position));
        feed[proofField] = payload;
        return revisions.Update(feed);
    }

    private static string RegisteredPlaylistReviewId(RegisteredNativePlaylistDelivery original, string payload) =>
        $"registered-playlist-review/{original.Author.AgreementId:N}/{original.Operation.OriginInstanceId:N}/{original.Operation.OperationId:N}/" +
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
}
