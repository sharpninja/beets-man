using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RatingChoiceType = "ResolveDirectNativeRatingConflict";

    internal Task<Outcome<ImmutableArray<DirectNativeRatingConflict>>> ReadDirectNativeRatingConflictsAsync(DirectPeerCatalogTarget target,
        Guid local, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<ImmutableArray<DirectNativeRatingConflict>>(repository =>
    {
        var selected = ResolveDirectNativeCatalog(repository, target, writable: false, token);
        if (selected is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: { } catalog })
            return selected is Outcome<SelectedDirectNativeCatalog?>.Success ? NativeEditDenied<ImmutableArray<DirectNativeRatingConflict>>() :
                NativeBaselineFailure<SelectedDirectNativeCatalog?, ImmutableArray<DirectNativeRatingConflict>>(selected);
        if (ResolveDirectNativeAppRecordScope(repository, target, local, catalog) is not { } scope)
            return NativeEditDenied<ImmutableArray<DirectNativeRatingConflict>>();
        var held = ReadHeldDirectNativeRating(scope, catalog.Binding, catalog.IsActive);
        return held is Outcome<HeldDirectNativeRating?>.Success found
            ? new Outcome<ImmutableArray<DirectNativeRatingConflict>>.Success(found.Value is { } value ? [value.Review] : [])
            : NativeBaselineFailure<HeldDirectNativeRating?, ImmutableArray<DirectNativeRatingConflict>>(held);
    }, token), token);

    internal Task<Outcome<DirectNativeRatingResolutionReceipt>> ResolveDirectNativeRatingConflictAsync(ResolveDirectNativeRatingConflict command,
        Guid local, Guid operation, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectNativeRatingResolutionReceipt>(repository =>
    {
        var expected = command.Expected;
        var selected = ResolveDirectNativeCatalog(repository, command.Target, writable: true, token);
        if (selected is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: { } catalog })
            return selected is Outcome<SelectedDirectNativeCatalog?>.Success ? NativeEditDenied<DirectNativeRatingResolutionReceipt>() :
                NativeBaselineFailure<SelectedDirectNativeCatalog?, DirectNativeRatingResolutionReceipt>(selected);
        if (ResolveDirectNativeAppRecordScope(repository, command.Target, local, catalog) is not { } scope || scope != expected.Scope ||
            expected.LocalCatalogId != catalog.Binding.LocalCatalogId || expected.StableTrackId == Guid.Empty || expected.Position <= 0 ||
            expected.OriginalOperationId == Guid.Empty || operation == Guid.Empty || operation == expected.OriginalOperationId ||
            !NativeReplicaEnrollmentProtocol.IsScopeDigest(expected.DeliveryDigest) || !DirectNativeRatingResolutionJson.IsOwner(expected.Local) ||
            command.Choice is not (DirectNativeMetadataChoice.KeepPeer or DirectNativeMetadataChoice.KeepLocal))
            return NativeEditDenied<DirectNativeRatingResolutionReceipt>();
        var rows = PendingRecords();
        var id = DirectNativeRatingChoiceKey(scope, operation);
        if (rows.FindById(id) is { } existing)
            return ReadDirectNativeRatingChoice(existing, scope, operation) is { } prior && prior.Expected == expected && prior.Choice == command.Choice
                ? new Outcome<DirectNativeRatingResolutionReceipt>.Success(prior) : StaleRatingChoice<DirectNativeRatingResolutionReceipt>();
        if (ReadHeldDirectNativeRating(scope, catalog.Binding, active: true) is not Outcome<HeldDirectNativeRating?>.Success { Value: { } held } ||
            held.Review.Token != expected || !AllowsDirectNativeRatingChoice(held.Review.ReviewState, command.Choice))
            return StaleRatingChoice<DirectNativeRatingResolutionReceipt>();

        var keepPeer = command.Choice == DirectNativeMetadataChoice.KeepPeer;
        var receipt = new DirectNativeRatingResolutionReceipt(operation, expected, command.Choice,
            keepPeer ? DirectNativeRatingResolutionState.PeerApplied : DirectNativeRatingResolutionState.AwaitingAuthor);
        if (keepPeer)
        {
            var changed = WriteResolvedDirectNativeRating(catalog.Binding, held.Mapping, held.Original.Accepted);
            if (changed is not Outcome<DirectNativeRatingConflictOwner>.Success)
                return NativeBaselineFailure<DirectNativeRatingConflictOwner, DirectNativeRatingResolutionReceipt>(changed);
            held.Row["State"] = "Accepted";
        }
        held.Row["RatingResolutionOperationId"] = operation;
        rows.Insert(WriteDirectNativeRatingChoice(id, receipt));
        return rows.Update(held.Row) ? new Outcome<DirectNativeRatingResolutionReceipt>.Success(receipt) :
            new Outcome<DirectNativeRatingResolutionReceipt>.DependencyFailure("direct-native-rating-resolution-unavailable", true);
    }, token), token);

    private Outcome<HeldDirectNativeRating?> ReadHeldDirectNativeRating(DirectNativeEditScope scope, NativeLibraryBinding binding, bool active)
    {
        var rows = DirectRatingScopeRows(scope).Where(row => RegisteredRevocationText(row, "State", "Held")).Take(2).ToArray();
        if (rows.Length == 0)
            return new Outcome<HeldDirectNativeRating?>.Success(null);
        var row = rows[0];
        if (rows.Length != 1 || !MatchesDirectNativeRatingReceipt(row, scope, binding.LocalCatalogId) ||
            ReadPersistedNativeRating(row["OriginalRating"], NativeRatingDeliveryJson.Default.NativeRatingDelivery) is not { } original ||
            ReadDirectNativeRatingProgress(scope, binding.LocalCatalogId) is not Outcome<DirectNativeRatingProgress>.Success { Value.ThroughPosition: var through } ||
            through == long.MaxValue || original.Position != through + 1 ||
            ReadDirectNativeEditMapping(binding, NativeEntityKind.Item, original.StableTrackId) is not { } mapping ||
            !TryReadHeldDirectNativeRatingValue(row["ObservedRating"], out var observed))
            return StaleRatingChoice<HeldDirectNativeRating?>();
        var local = ReadDirectNativeRatingConflictOwner(binding, mapping);
        var expected = new DirectNativeRatingConflictToken(scope, binding.LocalCatalogId, original.StableTrackId, original.Position,
            original.Operation.OperationId, NativeRatingDeliveryProtocol.Digest(original), local);
        var (reviewState, author) = ReadDirectNativeRatingChoiceStatus(row, expected);
        if (reviewState is null)
            return StaleRatingChoice<HeldDirectNativeRating?>();
        if (author is not null)
            expected = expected with { AuthorCompetitionDigest = DirectNativeRatingResolutionJson.Digest(author) };
        return new Outcome<HeldDirectNativeRating?>.Success(new(row, original, mapping,
            new(expected, original.Before, original.Accepted, observed, active, reviewState.Value, author?.Author)));
    }

    private (DirectNativeConflictReviewState? State, DirectNativeRatingResolutionResult? Author) ReadDirectNativeRatingChoiceStatus(
        BsonDocument held, DirectNativeRatingConflictToken expected)
    {
        if (held["RatingResolutionOperationId"].IsNull)
            return (DirectNativeConflictReviewState.Available, null);
        if (!held["RatingResolutionOperationId"].IsGuid || held["RatingResolutionOperationId"].AsGuid == Guid.Empty)
            return (null, null);
        var operation = held["RatingResolutionOperationId"].AsGuid;
        var saved = PendingRecords().FindById(DirectNativeRatingChoiceKey(expected.Scope, operation));
        var choice = saved is null ? null : ReadDirectNativeRatingChoice(saved, expected.Scope, operation);
        if (saved is null || choice is null || choice.Choice != DirectNativeMetadataChoice.KeepLocal ||
            choice.Expected with { Local = expected.Local } != expected)
            return (null, null);
        return choice.State switch
        {
            DirectNativeRatingResolutionState.AwaitingAuthor => (DirectNativeConflictReviewState.AwaitingAuthor, null),
            DirectNativeRatingResolutionState.Competing when ReadDirectNativeRatingAuthorResult(saved) is { } result &&
                DirectNativeRatingResolutionJson.Matches(new(1, operation, choice.Expected), result) => (DirectNativeConflictReviewState.AuthorCompeting, result),
            _ => (null, null)
        };
    }

    private static bool AllowsDirectNativeRatingChoice(DirectNativeConflictReviewState state, DirectNativeMetadataChoice choice) =>
        state == DirectNativeConflictReviewState.Available || state == DirectNativeConflictReviewState.AuthorCompeting && choice == DirectNativeMetadataChoice.KeepPeer;

    private DirectNativeRatingConflictOwner ReadDirectNativeRatingConflictOwner(NativeLibraryBinding binding, NativeEntityKey mapping)
    {
        var target = new NativeTrackRatingTarget(binding.LibraryId, binding.LocalCatalogId, mapping.StableEntityId, mapping.NativeKey, mapping.NativeIdentityDigest);
        var accepted = ReadNativeRatingSnapshot(target, mapping);
        return new(accepted.Accepted, accepted.CurrentTrackRevision);
    }

    private Outcome<DirectNativeRatingConflictOwner> WriteResolvedDirectNativeRating(NativeLibraryBinding binding, NativeEntityKey mapping,
        NativeAcceptedTrackRating? accepted)
    {
        long revision;
        try { revision = AdvanceLocalCatalogRevision(binding.LibraryId, Math.Max(mapping.LastObservedRevision, accepted?.AcceptedTrackRevision ?? 0)); }
        catch (OverflowException) { return new Outcome<DirectNativeRatingConflictOwner>.Conflict("track-rating-revision-exhausted", mapping.LastObservedRevision); }
        if (accepted is not null)
            SaveAcceptedNativeTrackRating(binding.LibraryId, mapping.StableEntityId, accepted);
        else
            database.GetCollection<BsonDocument>(NativeRatingCollection).Delete(NativeRatingId(binding.LibraryId, mapping.StableEntityId));
        var updated = mapping with { LastObservedRevision = revision };
        if (!database.GetCollection<BsonDocument>(NativeEntityKeys).Update(WriteNativeKey(updated)) ||
            ReadDirectNativeEditMapping(binding, NativeEntityKind.Item, mapping.StableEntityId) != updated)
            return new Outcome<DirectNativeRatingConflictOwner>.DependencyFailure("direct-native-rating-owner-readback-failed", true);
        var observed = ReadDirectNativeRatingConflictOwner(binding, updated);
        return observed.Accepted == accepted ? new Outcome<DirectNativeRatingConflictOwner>.Success(observed) :
            new Outcome<DirectNativeRatingConflictOwner>.DependencyFailure("direct-native-rating-owner-readback-failed", true);
    }

    private static bool TryReadHeldDirectNativeRatingValue(BsonValue value, out NativeAcceptedTrackRating? observed)
    {
        observed = null;
        if (value.IsNull)
            return true;
        if (!value.IsDocument || !value.AsDocument.ContainsKey("Rating") || !(value["Rating"].IsNull || value["Rating"].IsInt32) ||
            !value["AcceptedTrackRevision"].IsInt64)
            return false;
        observed = new(value["Rating"].IsInt32 ? value["Rating"].AsInt32 : null, value["AcceptedTrackRevision"].AsInt64);
        return observed.IsValid();
    }

    private static string DirectNativeRatingChoiceKey(DirectNativeEditScope scope, Guid operation) =>
        $"direct-native-rating-choice/{scope.LibraryId:N}/{scope.AgreementId:N}/{scope.BaselineSnapshotId:N}/{scope.AuthorInstanceId:N}/{scope.RecipientInstanceId:N}/{operation:N}";

    private static DirectNativeRatingResolutionReceipt? ReadDirectNativeRatingChoice(BsonDocument row, DirectNativeEditScope scope, Guid operation) =>
        RegisteredRevocationText(row, "CommandType", RatingChoiceType) && RegisteredRevocationText(row, "_id", DirectNativeRatingChoiceKey(scope, operation)) &&
        NativeBaselineGuid(row["LibraryId"], scope.LibraryId) && NativeBaselineGuid(row["AgreementId"], scope.AgreementId) &&
        NativeBaselineGuid(row["OriginInstanceId"], scope.RecipientInstanceId) && NativeBaselineGuid(row["OperationId"], operation) &&
        ReadPersistedNativeRating(row["Payload"], DirectNativeRatingResolutionJson.Default.DirectNativeRatingResolutionReceipt) is { } receipt &&
        receipt.ResolutionOperationId == operation && receipt.Expected.Scope == scope && RegisteredRevocationText(row, "State", receipt.State.ToString()) ? receipt : null;

    private static BsonDocument WriteDirectNativeRatingChoice(string id, DirectNativeRatingResolutionReceipt receipt) => new()
    {
        ["_id"] = id, ["CommandType"] = RatingChoiceType, ["LibraryId"] = receipt.Expected.Scope.LibraryId,
        ["AgreementId"] = receipt.Expected.Scope.AgreementId, ["OriginInstanceId"] = receipt.Expected.Scope.RecipientInstanceId,
        ["OperationId"] = receipt.ResolutionOperationId, ["State"] = receipt.State.ToString(),
        ["Payload"] = JsonSerializer.Serialize(receipt, DirectNativeRatingResolutionJson.Default.DirectNativeRatingResolutionReceipt)
    };

    private static Outcome<T> StaleRatingChoice<T>() => new Outcome<T>.Conflict("direct-native-rating-review-stale", null);

    private sealed record HeldDirectNativeRating(BsonDocument Row, NativeRatingDelivery Original, NativeEntityKey Mapping, DirectNativeRatingConflict Review);
}
