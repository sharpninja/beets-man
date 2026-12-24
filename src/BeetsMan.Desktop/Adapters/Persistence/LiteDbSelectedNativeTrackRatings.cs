using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string SelectedNativeTrackRatingType = "SetSelectedNativeTrackRating";

    /// <summary>Reads exact current selected native stars and the originating desktop's private overlay on the same read lane.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating and ac-rating-batch distinguish accepted null, absent value, and staged stars.</remarks>
    internal Task<Outcome<SelectedNativeTrackRating?>> ReadSelectedNativeTrackRatingAsync(LibraryBatchScope scope, NativeTrackRatingSelection selected,
        bool writable, CancellationToken token) => OnLaneAsync<SelectedNativeTrackRating?>(() =>
    {
        var checkedScope = AuthorizeSelectedNativeTrackRating(scope, selected, writable, token);
        if (checkedScope is not Outcome<bool>.Success)
            return NativeBaselineFailure<bool, SelectedNativeTrackRating?>(checkedScope);
        if (FindExactNativeRatedItem(selected.Track) is not { } mapping)
            return MissingRating<SelectedNativeTrackRating?>();
        var retained = ReadNativeRatingSnapshot(selected.Track, mapping);
        return WithBatchRepository<Outcome<SelectedNativeTrackRating?>>(batch =>
        {
            var state = batch.Read(scope);
            var stage = state.BatchId is { } batchId ? batch.ReadEntries(scope, batchId).LastOrDefault(entry =>
                entry.Change is LibraryBatchChange.TrackRating { Native.Selection: var selection } && selection == selected) : null;
            var working = stage?.Change is LibraryBatchChange.TrackRating staged
                ? new TrackRatingState(selected.Track.StableTrackId, staged.Rating, retained.CurrentTrackRevision, batch.FindStage(scope, stage.OperationId)?.Receipt)
                : new TrackRatingState(selected.Track.StableTrackId, retained.Accepted?.Rating, retained.CurrentTrackRevision);
            return new Outcome<SelectedNativeTrackRating?>.Success(new(working, new(selected, retained.Accepted)));
        });
    }, token);

    /// <summary>Commits one exact selected native rating through the app-owned repository and its original receipt.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories checks native ownership and the accepted batch-disabled route under one transaction.</remarks>
    internal Task<Outcome<TrackRatingState>> WriteSelectedNativeTrackRatingAsync(LibraryBatchScope scope, NativeTrackRatingSelection selection,
        SetTrackRating command, Guid operation, CancellationToken token) =>
        OnLaneAsync(() => Transact<TrackRatingState>(() =>
        {
            var authority = AuthorizeSelectedNativeTrackRating(scope, selection, true, token);
            if (authority is not Outcome<bool>.Success)
                return NativeBaselineFailure<bool, TrackRatingState>(authority);
            if (selection.Track.StableTrackId != command.TrackId || operation == Guid.Empty ||
                !WithBatchRepository(batch => batch.IsDirect(scope, operation)))
                return new Outcome<TrackRatingState>.Invalid([new("native-track-rating-local-approval-unavailable")]);
            var operations = PendingRecords();
            var intent = SelectedNativeTrackRatingIntent(scope, selection, command);
            if (operations.FindById(SelectedNativeTrackRatingKey(scope, operation)) is { } original)
                return ReadSelectedNativeTrackRatingReceipt(original, scope, intent);
            if (FindExactNativeRatedItem(selection.Track) is not { } mapping)
                return MissingRating<TrackRatingState>();
            if (mapping.LastObservedRevision != command.ExpectedTrackRevision)
                return new Outcome<TrackRatingState>.Conflict("stale-track-rating", mapping.LastObservedRevision);
            var before = ReadNativeRatingSnapshot(selection.Track, mapping).Accepted;
            return ApplySelectedNativeTrackRating(scope, selection, mapping, before, command.Rating, operation, intent);
        }, token), token);

    /// <summary>Fences the selected native profile and exact receiving baseline before each local accepted effect.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review preserves approved offline ownership and prevents edits with stale or revoked scope.</remarks>
    private Outcome<bool> AuthorizeSelectedNativeTrackRating(LibraryBatchScope scope, NativeTrackRatingSelection selected, bool writable, CancellationToken token)
    {
        if (selected.Track.LibraryId != scope.LibraryId || scope.OriginInstanceId == Guid.Empty || !selected.Track.IsValid() ||
            database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(selected.ProfileId) is not { } row ||
            ReadNativeBinding(row) is not { } binding || binding.Revision != selected.BindingRevision || binding.LibraryId != scope.LibraryId ||
            binding.LocalCatalogId != selected.Track.LocalCatalogId)
            return new Outcome<bool>.Conflict("native-track-rating-binding-changed", null);
        if (scope.NativeDirectCatalog is { } target)
            return VerifySelectedDirectRating(scope, selected, target, writable, token);
        if (scope.IsDirectPeer)
            return new Outcome<bool>.Invalid([new("native-track-rating-scope-unavailable")]);
        if (selected.AgreementId is not { } agreement)
            return selected.SnapshotId is null && binding.MigrationReviewId is not null ? new Outcome<bool>.Success(true) :
                new Outcome<bool>.Conflict("native-track-rating-binding-changed", null);

        var checkedReplica = ReadSelectedRegisteredNativeReplica(scope.LibraryId, scope.OriginInstanceId);
        if (checkedReplica is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: var replica })
            return NativeBaselineFailure<SelectedRegisteredNativeReplica?, bool>(checkedReplica);
        if (replica is null || replica.Binding != binding || replica.AgreementId != agreement || replica.SnapshotId != selected.SnapshotId)
            return new Outcome<bool>.Conflict("native-track-rating-binding-changed", null);
        if (writable && RegisteredRatingWriteIsHeld(selected, scope.OriginInstanceId))
            return new Outcome<bool>.Conflict("registered-native-rating-review-pending", null);
        return writable && IsRegisteredNativeReplicaRevoked(scope.LibraryId, agreement, scope.OriginInstanceId)
            ? new Outcome<bool>.Conflict("native-registered-agreement-revoked", null) : new Outcome<bool>.Success(true);
    }

    /// <summary>Reopens the approved Direct baseline under the current on-disk peer identity and catalog.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment compares selected native scope before applying stars.</remarks>
    private Outcome<bool> VerifySelectedDirectRating(LibraryBatchScope scope, NativeTrackRatingSelection selected, DirectPeerCatalogTarget target,
        bool writable, CancellationToken token)
    {
        if (selected.AgreementId != target.AgreementId || selected.Track.LocalCatalogId != target.LocalCatalogId)
            return new Outcome<bool>.Conflict("native-track-rating-binding-changed", null);
        var repository = new DirectPeerAgreements(database);
        try
        {
            var selectedDirect = ResolveDirectNativeCatalog(repository, target, writable, token);
            if (selectedDirect is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var direct })
                return NativeBaselineFailure<SelectedDirectNativeCatalog?, bool>(selectedDirect);
            return direct is not null && direct.SnapshotId == selected.SnapshotId && direct.LocalInstanceId == scope.OriginInstanceId
                ? new Outcome<bool>.Success(true) : new Outcome<bool>.Conflict("native-track-rating-binding-changed", null);
        }
        finally { repository.Close(); }
    }

    /// <summary>Writes the app-owned rating, exact mapping and local operation receipt together.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating preserves owned retry, revision and explicit clears without modifying beets or audio.</remarks>
    private Outcome<TrackRatingState> ApplySelectedNativeTrackRating(LibraryBatchScope scope, NativeTrackRatingSelection selection, NativeEntityKey mapping,
        NativeAcceptedTrackRating? previous, int? rating, Guid operation, string intent, long? agreedRevision = null)
    {
        long updated;
        try { updated = agreedRevision ?? AdvanceLocalCatalogRevision(scope.LibraryId, mapping.LastObservedRevision); }
        catch (OverflowException) { return new Outcome<TrackRatingState>.Conflict("track-rating-revision-exhausted", mapping.LastObservedRevision); }
        var accepted = new NativeAcceptedTrackRating(rating, updated);
        var fresh = mapping with { LastObservedRevision = updated };
        SaveAcceptedNativeTrackRating(scope.LibraryId, mapping.StableEntityId, accepted);
        if (!database.GetCollection<BsonDocument>(NativeEntityKeys).Update(WriteNativeKey(fresh)))
            return new Outcome<TrackRatingState>.DependencyFailure("native-track-rating-mapping-unavailable", false);
        var receipt = new TrackRatingState(mapping.StableEntityId, rating, updated);
        var row = new BsonDocument
        {
            ["_id"] = SelectedNativeTrackRatingKey(scope, operation), ["LibraryId"] = scope.LibraryId, ["OriginInstanceId"] = scope.OriginInstanceId,
            ["OperationId"] = operation, ["CommandType"] = SelectedNativeTrackRatingType, ["State"] = "Accepted",
            ["RatingIntent"] = intent, ["RatingReceipt"] = System.Text.Json.JsonSerializer.Serialize(receipt)
        };
        if (!QueueSelectedNativeRating(row, scope, selection, previous, accepted, operation))
            return new Outcome<TrackRatingState>.Conflict("native-track-rating-delivery-scope-changed", mapping.LastObservedRevision);
        PendingRecords().Insert(row);
        return new Outcome<TrackRatingState>.Success(receipt);
    }

    private static Outcome<TrackRatingState> ReadSelectedNativeTrackRatingReceipt(BsonDocument original, LibraryBatchScope scope, string intent)
    {
        if (!RegisteredRevocationText(original, "CommandType", SelectedNativeTrackRatingType) ||
            !RegisteredRevocationText(original, "RatingIntent", intent) || !NativeBaselineGuid(original["LibraryId"], scope.LibraryId) ||
            !NativeBaselineGuid(original["OriginInstanceId"], scope.OriginInstanceId) || !original["RatingReceipt"].IsString)
            return new Outcome<TrackRatingState>.Conflict("operation-intent-mismatch", null);
        TrackRatingState? receipt;
        try { receipt = System.Text.Json.JsonSerializer.Deserialize<TrackRatingState>(original["RatingReceipt"].AsString); }
        catch (System.Text.Json.JsonException) { return new Outcome<TrackRatingState>.DependencyFailure("native-track-rating-receipt-invalid", false); }
        return receipt is not null && receipt.TrackRevision > 0 && receipt.Stage is null
            ? new Outcome<TrackRatingState>.Success(receipt) :
                new Outcome<TrackRatingState>.DependencyFailure("native-track-rating-receipt-invalid", false);
    }

    private static string SelectedNativeTrackRatingKey(LibraryBatchScope scope, Guid operation) =>
        $"native-rating/{scope.LibraryId:N}/{scope.NativeDirectCatalog?.AgreementId:N}/{scope.OriginInstanceId:N}/{operation:N}";

    private static string SelectedNativeTrackRatingIntent(LibraryBatchScope scope, NativeTrackRatingSelection selection, SetTrackRating command) =>
        System.Text.Json.JsonSerializer.Serialize(new { scope.LibraryId, scope.OriginInstanceId, Selection = selection, Command = command });
}
