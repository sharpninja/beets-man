using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore : IHostRegisteredNativePlaylistRecipientConflicts
{
    private const string PlaylistRecipientReview = "RegisteredNativePlaylistRecipientReview";
    private const string PlaylistRecipientDecision = "RegisteredNativePlaylistRecipientDecision";
    private const string RegisteredPlaylistRecipientFeedProof = "NativePlaylistRecipientPublication";

    /// <summary>Authenticates the held foreign position and reads back the actual complete Host group.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps the recipient decision distinct from an outbound author slot.</remarks>
    Task<HostOutcome<RegisteredNativePlaylistRecipientReview>> IHostRegisteredNativePlaylistRecipientConflicts.ReadPlaylistRecipientConflictAsync(
        Guid library, AuthenticatedHostInstance caller, ReadRegisteredNativePlaylistRecipientConflict query, CancellationToken token) =>
        ExecuteAsync<RegisteredNativePlaylistRecipientReview>(_ =>
        {
            var source = VerifyPlaylistRecipientSource(library, caller, query.Access, query.Original);
            if (source is not HostOutcome<Guid[]>.Success { Value: var playlists })
                return source.PropagateFailure<RegisteredNativePlaylistRecipientReview>();
            if (ReadPlaylistRecipientIncumbents(library, playlists) is not { } owners)
                return StalePlaylistRecipientReview<RegisteredNativePlaylistRecipientReview>();
            var through = ReadFeedHead(database, library)["CurrentRevision"].AsInt64;
            var review = new RegisteredNativePlaylistRecipientReview(query.Original, through, owners);
            if (!RegisteredNativePlaylistRecipientJson.IsReview(review))
                return StalePlaylistRecipientReview<RegisteredNativePlaylistRecipientReview>();

            var encoded = EncodePlaylistRecipientReview(review);
            var key = PlaylistRecipientReviewKey(query.Access, caller.InstanceId, encoded);
            var operations = database.GetCollection<BsonDocument>("operation_receipts");
            if (operations.FindById(key) is { } previous)
                return Text(previous, "Type") == PlaylistRecipientReview && Text(previous, "Result") == encoded
                    ? new HostOutcome<RegisteredNativePlaylistRecipientReview>.Success(review)
                    : StalePlaylistRecipientReview<RegisteredNativePlaylistRecipientReview>();
            operations.Insert(new BsonDocument
            {
                ["_id"] = key, ["LibraryId"] = library, ["AgreementId"] = query.Access.Enrollment.AgreementId,
                ["OriginInstanceId"] = caller.InstanceId, ["OperationId"] = query.Original.Operation.OperationId,
                ["IntentFingerprint"] = query.Original.PublicationDigest, ["Type"] = PlaylistRecipientReview, ["Result"] = encoded
            });
            return new HostOutcome<RegisteredNativePlaylistRecipientReview>.Success(review);
        }, token);

    Task<HostOutcome<RegisteredNativePlaylistRecipientReceipt>> IHostRegisteredNativePlaylistRecipientConflicts.ResolvePlaylistRecipientConflictAsync(
        Guid library, AuthenticatedHostInstance caller, ResolveRegisteredNativePlaylistRecipientConflict request, CancellationToken token) =>
        ExecuteAsync<RegisteredNativePlaylistRecipientReceipt>(_ => SettlePlaylistRecipientConflict(library, caller, request), token);

    /// <summary>Publishes at most one complete replacement after independently matching reviewed owning versions.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories writes the Host choice receipt, verified app-owned editions and optional feed together.</remarks>
    private HostOutcome<RegisteredNativePlaylistRecipientReceipt> SettlePlaylistRecipientConflict(Guid library, AuthenticatedHostInstance caller,
        ResolveRegisteredNativePlaylistRecipientConflict request)
    {
        if (!RegisteredNativePlaylistRecipientJson.IsDecision(request) || request.RecipientInstanceId != caller.InstanceId)
            return new HostOutcome<RegisteredNativePlaylistRecipientReceipt>.Forbidden();
        var authority = PlaylistRecipientAuthorized(library, caller, request.Access, request.Review.Original);
        if (authority is not HostOutcome<bool>.Success)
            return authority.PropagateFailure<RegisteredNativePlaylistRecipientReceipt>();

        var operations = database.GetCollection<BsonDocument>("operation_receipts");
        var operation = new HostOperationKey(caller.InstanceId, request.DecisionId);
        var key = OperationId(operation);
        if (operations.FindById(key) is { } replay)
            return ReadPlaylistRecipientDecision(request, replay) is { } previous
                ? new HostOutcome<RegisteredNativePlaylistRecipientReceipt>.Success(previous)
                : StalePlaylistRecipientReview<RegisteredNativePlaylistRecipientReceipt>();

        var source = ReadPlaylistRecipientSource(library, request.Review.Original);
        if (source is not HostOutcome<Guid[]>.Success { Value: var playlists })
            return source.PropagateFailure<RegisteredNativePlaylistRecipientReceipt>();
        if (!playlists.SequenceEqual(request.Review.Host.Select(item => item.PlaylistId)))
            return StalePlaylistRecipientReview<RegisteredNativePlaylistRecipientReceipt>();
        var encoded = EncodePlaylistRecipientReview(request.Review);
        if (operations.FindById(PlaylistRecipientReviewKey(request.Access, caller.InstanceId, encoded)) is not { } reviewed ||
            Text(reviewed, "Type") != PlaylistRecipientReview || Text(reviewed, "Result") != encoded ||
            !string.Equals(Text(reviewed, "IntentFingerprint"), request.Review.Original.PublicationDigest, StringComparison.Ordinal) ||
            ReadPlaylistRecipientIncumbents(library, playlists) is not { } owners ||
            !RegisteredNativePlaylistConflictProtocol.SameEditions(owners, request.Review.Host))
            return StalePlaylistRecipientReview<RegisteredNativePlaylistRecipientReceipt>();

        var position = ReadFeedHead(database, library)["CurrentRevision"].AsInt64;
        var keepLocal = request.Choice == RegisteredNativeAppConflictChoice.KeepLocal;
        if (keepLocal && (position == long.MaxValue || owners.Any(item => item.Edition?.Revision == long.MaxValue)))
            return new HostOutcome<RegisteredNativePlaylistRecipientReceipt>.Unavailable("registered-native-playlist-recipient-position-exhausted");
        var published = keepLocal ? BuildPlaylistRecipientReplacement(request.Local, owners) : [];
        if (!PlaylistRecipientDestinationsResolve(library, published))
            return StalePlaylistRecipientReview<RegisteredNativePlaylistRecipientReceipt>();
        RegisteredPlaylistIncumbent[] accepted = keepLocal
            ? [.. published.Select(item => new RegisteredPlaylistIncumbent(item.Accepted.PlaylistId, item.Accepted))] : owners;
        var decision = new NativeReplicaOperationKey(library, request.Access.Enrollment.AgreementId, caller.InstanceId, request.DecisionId);
        var result = new RegisteredNativePlaylistRecipientReceipt(decision, RegisteredNativePlaylistRecipientJson.Fingerprint(request),
            keepLocal ? position + 1 : position, accepted, published);
        if (!RegisteredNativePlaylistRecipientJson.IsSettlement(request, result))
            return StalePlaylistRecipientReview<RegisteredNativePlaylistRecipientReceipt>();
        if (keepLocal && !WritePlaylistRecipientReplacement(library, operation, request.Review.Original, result))
            return new HostOutcome<RegisteredNativePlaylistRecipientReceipt>.Unavailable("registered-native-playlist-recipient-replacement-unavailable");
        operations.Insert(new BsonDocument
        {
            ["_id"] = key, ["LibraryId"] = library, ["AgreementId"] = decision.AgreementId, ["OriginInstanceId"] = caller.InstanceId,
            ["OperationId"] = request.DecisionId, ["IntentFingerprint"] = result.DecisionDigest,
            ["Receipt"] = new BsonDocument
            {
                ["Type"] = PlaylistRecipientDecision, ["Version"] = 1,
                ["Result"] = JsonSerializer.Serialize(result, RegisteredNativePlaylistRecipientJson.Default.RegisteredNativePlaylistRecipientReceipt)
            }
        });
        return operations.FindById(key) is { } saved && ReadPlaylistRecipientDecision(request, saved) is { } verified
            ? new HostOutcome<RegisteredNativePlaylistRecipientReceipt>.Success(verified)
            : new HostOutcome<RegisteredNativePlaylistRecipientReceipt>.Unavailable("registered-native-playlist-recipient-receipt-unavailable");
    }

    private HostOutcome<Guid[]> VerifyPlaylistRecipientSource(Guid library, AuthenticatedHostInstance caller, RegisteredNativeEditAccess access,
        RegisteredNativePlaylistRecipientSource original)
    {
        var authority = PlaylistRecipientAuthorized(library, caller, access, original);
        return authority is HostOutcome<bool>.Success ? ReadPlaylistRecipientSource(library, original) : authority.PropagateFailure<Guid[]>();
    }

    private HostOutcome<bool> PlaylistRecipientAuthorized(Guid library, AuthenticatedHostInstance caller, RegisteredNativeEditAccess access,
        RegisteredNativePlaylistRecipientSource original)
    {
        if (access is not { Enrollment: not null } || !RegisteredNativePlaylistRecipientJson.IsSource(original) || caller.LibraryId != library ||
            original.Operation.LibraryId != library || original.Operation.OriginInstanceId == caller.InstanceId ||
            original.HostPosition <= access.StartingCheckpoint)
            return new HostOutcome<bool>.Forbidden();
        var authorized = CheckRegisteredNativeEditAccess(access, caller);
        if (authorized is not HostOutcome<bool>.Success)
            return authorized;
        var pin = ReadNativeBaselinePin(access.Enrollment, access.SnapshotId, caller);
        return pin is HostOutcome<HostNativeBaselinePin?>.Success { Value.Scope.OriginInstanceId: var host } && host == original.HostInstanceId
            ? new HostOutcome<bool>.Success(true) : new HostOutcome<bool>.Forbidden();
    }

    private HostOutcome<Guid[]> ReadPlaylistRecipientSource(Guid library, RegisteredNativePlaylistRecipientSource original)
    {
        var feed = database.GetCollection<BsonDocument>("revision_changes").FindById(FeedId(library, original.HostPosition));
        if (feed is null)
            return StalePlaylistRecipientReview<Guid[]>();
        if (ReadRegisteredPlaylistFeed(feed, library, original.HostPosition) is { } ordinary &&
            RegisteredNativePlaylistRecipientJson.Identify(ordinary) == original)
            return new HostOutcome<Guid[]>.Success([.. (ordinary.Resolution?.Result.Published ?? ordinary.Delivery.Changes)
                .Select(item => item.Accepted.PlaylistId)]);
        if (ReadRegisteredPlaylistRecipientFeed(feed, library, original.HostPosition) is { } replacement &&
            RegisteredNativePlaylistRecipientJson.Identify(replacement) == original)
            return new HostOutcome<Guid[]>.Success([.. replacement.Receipt.Published.Select(item => item.Accepted.PlaylistId)]);
        return StalePlaylistRecipientReview<Guid[]>();
    }

    private RegisteredPlaylistIncumbent[]? ReadPlaylistRecipientIncumbents(Guid library, Guid[] ids)
    {
        var playlists = database.GetCollection<BsonDocument>("saved_playlists");
        var output = new List<RegisteredPlaylistIncumbent>();
        foreach (var id in ids)
        {
            var row = playlists.FindById(id);
            if (row is null || !row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != library)
                return null;
            output.Add(new(id, RegisteredHostEdition(ReadPlaylist(row))));
        }
        return [.. output];
    }

    private static RegisteredNativePlaylistChange[] BuildPlaylistRecipientReplacement(RegisteredPlaylistIncumbent[] local,
        RegisteredPlaylistIncumbent[] host) =>
        [.. local.Zip(host, (owned, previous) => new RegisteredNativePlaylistChange(owned.Edition! with
            { Revision = previous.Edition!.Revision + 1 }, RegisteredNativePlaylistProtocol.Digest(previous.Edition!)))];

    private bool PlaylistRecipientDestinationsResolve(Guid library, RegisteredNativePlaylistChange[] changes) =>
        changes.All(change => change.Accepted.Entries.All(entry => ReadRegisteredHostNativeMapping(library, NativeEntityKind.Item, entry.TrackId) is not null &&
            (entry.AlbumContextId is not { } album || ReadRegisteredHostNativeMapping(library, NativeEntityKind.Album, album) is not null)));

    private bool WritePlaylistRecipientReplacement(Guid library, HostOperationKey operation, RegisteredNativePlaylistRecipientSource original,
        RegisteredNativePlaylistRecipientReceipt result)
    {
        var publication = new RegisteredNativePlaylistRecipientPublication(original, result);
        var encoded = JsonSerializer.Serialize(publication, RegisteredNativePlaylistRecipientJson.Default.RegisteredNativePlaylistRecipientPublication);
        if (!WriteRegisteredPlaylistSettlementFeed(library, operation, result.HostPosition, result.Published, encoded, RegisteredPlaylistRecipientFeedProof))
            return false;
        var record = database.GetCollection<BsonDocument>("revision_changes").FindById(FeedId(library, result.HostPosition));
        return record is not null && ReadRegisteredPlaylistRecipientFeed(record, library, result.HostPosition) is { } verified &&
            RegisteredNativePlaylistRecipientJson.Identify(verified) == RegisteredNativePlaylistRecipientJson.Identify(publication);
    }

    /// <summary>Verifies the exact typed replacement against each owning generic playlist effect from the same position.</summary>
    private static RegisteredNativePlaylistRecipientPublication? ReadRegisteredPlaylistRecipientFeed(BsonDocument row, Guid library, long position)
    {
        if (Text(row, RegisteredPlaylistRecipientFeedProof) is not { } encoded || !row["Changes"].IsArray ||
            ReadRegisteredNativeEditJson(encoded, RegisteredNativePlaylistRecipientJson.Default.RegisteredNativePlaylistRecipientPublication) is not { } published ||
            !RegisteredNativePlaylistRecipientJson.IsPublication(published, library, position) ||
            !row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != library || !row["Revision"].IsInt64 || row["Revision"].AsInt64 != position ||
            !row["OperationId"].IsGuid || row["OperationId"].AsGuid != published.Receipt.Decision.OperationId ||
            !row["OriginInstanceId"].IsGuid || row["OriginInstanceId"].AsGuid != published.Receipt.Decision.OriginInstanceId ||
            row["Changes"].AsArray.Count != published.Receipt.Published.Length)
            return null;
        return row["Changes"].AsArray.Zip(published.Receipt.Published).All(pair =>
        {
            var edition = pair.Second.Accepted;
            var expected = FeedUpsert("Playlist", WritePlaylist(new(library, edition.PlaylistId, edition.Revision, edition.Name, [.. edition.Entries])));
            return expected.Equals(pair.First);
        }) ? published : null;
    }

    private static RegisteredNativePlaylistRecipientReceipt? ReadPlaylistRecipientDecision(ResolveRegisteredNativePlaylistRecipientConflict request,
        BsonDocument row)
    {
        if (!row["Receipt"].IsDocument || row["Receipt"].AsDocument is not { } body || Text(body, "Type") != PlaylistRecipientDecision ||
            !body["Version"].IsInt32 || body["Version"].AsInt32 != 1 || Text(body, "Result") is not { } encoded ||
            ReadRegisteredNativeEditJson(encoded, RegisteredNativePlaylistRecipientJson.Default.RegisteredNativePlaylistRecipientReceipt) is not { } receipt ||
            !RegisteredNativePlaylistRecipientJson.IsSettlement(request, receipt) ||
            !row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != receipt.Decision.LibraryId ||
            !row["AgreementId"].IsGuid || row["AgreementId"].AsGuid != receipt.Decision.AgreementId ||
            !row["OriginInstanceId"].IsGuid || row["OriginInstanceId"].AsGuid != receipt.Decision.OriginInstanceId ||
            !row["OperationId"].IsGuid || row["OperationId"].AsGuid != receipt.Decision.OperationId ||
            !string.Equals(Text(row, "IntentFingerprint"), receipt.DecisionDigest, StringComparison.Ordinal))
            return null;
        return receipt;
    }

    private static string EncodePlaylistRecipientReview(RegisteredNativePlaylistRecipientReview review) =>
        JsonSerializer.Serialize(review, RegisteredNativePlaylistRecipientJson.Default.RegisteredNativePlaylistRecipientReview);

    private static string PlaylistRecipientReviewKey(RegisteredNativeEditAccess access, Guid recipient, string body) =>
        $"registered-playlist-recipient-review/{access.Enrollment.LibraryId:N}/{access.Enrollment.AgreementId:N}/{access.SnapshotId:N}/" +
        $"{access.LocalCatalogId:N}/{recipient:N}/{HashKey(body)}";

    private static HostOutcome<T> StalePlaylistRecipientReview<T>() =>
        new HostOutcome<T>.Rejected("registered-native-playlist-recipient-review-changed", Conflict: true);
}
