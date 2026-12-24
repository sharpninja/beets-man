using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore : IHostRegisteredNativeFavoriteResolutionStore
{
    private const string RegisteredFavoriteResolutionType = "RegisteredNativeFavoriteResolution";

    Task<HostOutcome<RegisteredNativeFavoriteResolutionReceipt>> IHostRegisteredNativeFavoriteResolutionStore.ResolveRegisteredNativeFavoriteAsync(
        Guid library, AuthenticatedHostInstance caller, SubmitRegisteredNativeFavoriteResolution request, CancellationToken token) =>
        ExecuteAsync<RegisteredNativeFavoriteResolutionReceipt>(_ => ResolveRegisteredFavorite(library, caller, request), token);

    /// <summary>Commits original author order, optional changed favorite and replay proof as one Host transaction.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation compares the reviewed competing position and current owner before changing or acknowledging anything.</remarks>
    private HostOutcome<RegisteredNativeFavoriteResolutionReceipt> ResolveRegisteredFavorite(Guid library, AuthenticatedHostInstance caller,
        SubmitRegisteredNativeFavoriteResolution request)
    {
        if (!RegisteredNativeFavoriteResolutionJson.Valid(request) || caller.LibraryId != library ||
            request.Expected.LocalOperation.LibraryId != library || request.Expected.LocalOperation.OriginInstanceId != caller.InstanceId)
            return new HostOutcome<RegisteredNativeFavoriteResolutionReceipt>.Rejected("registered-native-favorite-resolution-invalid");
        var active = CheckRegisteredNativeEditAccess(request.Access, caller);
        if (active is not HostOutcome<bool>.Success)
            return active.PropagateFailure<RegisteredNativeFavoriteResolutionReceipt>();
        var expected = request.Expected;
        var id = OperationId(new HostOperationKey(caller.InstanceId, request.ResolutionOperationId));
        var receipts = database.GetCollection<BsonDocument>("operation_receipts");
        var digest = RegisteredNativeFavoriteResolutionJson.Digest(request);
        if (receipts.FindById(id) is { } previous)
        {
            var prior = previous["Receipt"].IsDocument && Text(previous["Receipt"].AsDocument, "Type") == RegisteredFavoriteResolutionType &&
                Text(previous["Receipt"].AsDocument, "Result") is { } json
                ? ReadRegisteredNativeEditJson(json,
                    RegisteredNativeFavoriteResolutionJson.Default.RegisteredNativeFavoriteResolutionReceipt) : null;
            return GuidMatches(previous["LibraryId"], library) && GuidMatches(previous["AgreementId"], expected.LocalOperation.AgreementId) &&
                GuidMatches(previous["OriginInstanceId"], caller.InstanceId) && Text(previous, "IntentFingerprint") == digest &&
                RegisteredNativeFavoriteResolutionJson.IsReceipt(request, prior) ? new HostOutcome<RegisteredNativeFavoriteResolutionReceipt>.Success(prior!) :
                new HostOutcome<RegisteredNativeFavoriteResolutionReceipt>.Rejected("registered-native-favorite-resolution-operation-reused", Conflict: true);
        }

        var recordId = LibraryRecordIdentity.Favorite(library, expected.TrackId);
        var current = database.GetCollection<BsonDocument>(ListeningRecords).FindById(recordId);
        if (current is null || !GuidMatches(current["LibraryId"], library) || Text(current, "Kind") != nameof(CatalogEntityKind.Favorite) ||
            current["Revision"].AsInt64 != expected.HostPosition || !IsLibraryRecordDeleted(current) != expected.HostIsFavorite ||
            !MatchesRegisteredFavoriteReview(library, recordId, expected))
            return new HostOutcome<RegisteredNativeFavoriteResolutionReceipt>.Rejected("registered-native-favorite-host-review-changed",
                current?["Revision"].AsInt64, Conflict: true);
        var resolved = AcceptRegisteredNativeListener(library, caller, new(request.Access, request.Local), request);
        if (resolved is not HostOutcome<RegisteredNativeListenerReceipt>.Success { Value: var localReceipt })
            return resolved.PropagateFailure<RegisteredNativeFavoriteResolutionReceipt>();
        var receipt = new RegisteredNativeFavoriteResolutionReceipt(request.ResolutionOperationId, expected, request.Choice, localReceipt,
            request.Choice == RegisteredNativeAppConflictChoice.KeepHost ? expected.HostIsFavorite : expected.LocalIsFavorite);
        if (!RegisteredNativeFavoriteResolutionJson.IsReceipt(request, receipt))
            return new HostOutcome<RegisteredNativeFavoriteResolutionReceipt>.Unavailable("registered-native-favorite-resolution-readback-failed");
        var proof = new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = library, ["AgreementId"] = expected.LocalOperation.AgreementId, ["OriginInstanceId"] = caller.InstanceId,
            ["OperationId"] = request.ResolutionOperationId, ["IntentFingerprint"] = digest,
            ["Receipt"] = new BsonDocument { ["Type"] = RegisteredFavoriteResolutionType, ["Version"] = 1,
                ["Result"] = JsonSerializer.Serialize(receipt, RegisteredNativeFavoriteResolutionJson.Default.RegisteredNativeFavoriteResolutionReceipt) }
        };
        receipts.Insert(proof);
        return receipts.FindById(id) is { } saved && saved.Equals(proof) ? new HostOutcome<RegisteredNativeFavoriteResolutionReceipt>.Success(receipt) :
            new HostOutcome<RegisteredNativeFavoriteResolutionReceipt>.Unavailable("registered-native-favorite-resolution-readback-failed");
    }

    /// <summary>Reads the exact conflicting favorite from retained authenticated feed evidence.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation supports typed Native and pre-cutover ordinary Host publications.</remarks>
    private bool MatchesRegisteredFavoriteReview(Guid library, Guid recordId, RegisteredNativeFavoriteConflict expected)
    {
        var row = database.GetCollection<BsonDocument>("revision_changes").FindById(FeedId(library, expected.HostPosition));
        if (row is null || !GuidMatches(row["OriginInstanceId"], expected.HostOriginInstanceId) || !GuidMatches(row["OperationId"], expected.HostOperationId) ||
            !row["Changes"].IsArray)
            return false;
        var effect = ReadRegisteredNativeListenerFeed(row, library, expected.HostPosition)?.Effect ??
            ReadReplicaRevision(row, library, expected.HostPosition)?.Changes.SingleOrDefault(change =>
                change.Kind == CatalogEntityKind.Favorite && change.RecordId == recordId);
        if (effect is not { Kind: CatalogEntityKind.Favorite } || effect.RecordId != recordId)
            return false;
        return expected.HostIsFavorite ? effect is { Operation: CatalogEntityOperation.Upsert, Entity: ReplicaFavorite favorite } && favorite.TrackId == expected.TrackId :
            effect is { Operation: CatalogEntityOperation.Delete, Entity: null };
    }
}
