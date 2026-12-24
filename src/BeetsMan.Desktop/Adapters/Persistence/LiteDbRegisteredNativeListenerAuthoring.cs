using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RegisteredListenerOutboxType = "RegisteredNativeListenerDelivery";
    private const string RegisteredListenerDeliveryField = "ListenerDelivery";
    private const string RegisteredListenerAckField = "ListenerAcknowledgment";

    /// <summary>Reads the exact selected native Item and bound snapshot for a private favorite review.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review fences the review to the active admitted native mapping.</remarks>
    internal Task<Outcome<RegisteredNativeListenerSelection?>> ReadRegisteredNativeListenerSelectionAsync(LibraryRecordScope scope, Guid track,
        CancellationToken token) => OnLaneAsync<RegisteredNativeListenerSelection?>(() =>
    {
        var loaded = ActiveRegisteredListener(scope, track);
        return loaded is Outcome<RegisteredNativeEditAuthority>.Success { Value: var owned }
            ? new Outcome<RegisteredNativeListenerSelection?>.Success(new(owned.Access.Enrollment.AgreementId, owned.Access.SnapshotId,
                owned.Binding.LocalCatalogId, owned.Binding.Revision))
            : NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativeListenerSelection?>(loaded);
    }, token);

    /// <summary>Reads committed replica stars and overlays only this desktop's private favorite batch.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review keeps the approved value unchanged until the sealed batch is accepted.</remarks>
    internal Task<Outcome<FavoriteState>> ReadSelectedRegisteredFavoriteAsync(LibraryRecordScope scope, Guid track, CancellationToken token) =>
        OnLaneAsync<FavoriteState>(() =>
        {
            var loaded = ReadSelectedRegisteredNativeReplica(scope.LibraryId, scope.OriginInstanceId);
            if (loaded is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: { } selection } ||
                !NativeListenerTrackExists(scope.LibraryId, selection.Binding.LocalCatalogId, track))
                return new Outcome<FavoriteState>.Invalid([new("library-track-unavailable")]);
            var accepted = NativeFavorite(scope.LibraryId, track);
            var batchScope = new LibraryBatchScope(scope.LibraryId, scope.OriginInstanceId);
            return WithBatchRepository<Outcome<FavoriteState>>(batch =>
            {
                var staged = batch.Read(batchScope).BatchId is { } batchId ? batch.ReadEntries(batchScope, batchId)
                    .Select(entry => entry.Change).OfType<LibraryBatchChange.Favorite>().LastOrDefault(favorite =>
                        favorite.TrackId == track && favorite.RegisteredNative == new RegisteredNativeListenerSelection(selection.AgreementId,
                            selection.SnapshotId, selection.Binding.LocalCatalogId, selection.Binding.Revision)) : null;
                return SuccessRecord(staged is null ? accepted : accepted with { IsFavorite = staged.IsFavorite, PendingSync = true });
            });
        }, token);

    /// <summary>Accepts a normal favorite against the selected local Item and atomically makes its exact approved operation eligible for reconnect.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation uses the existing batch-disabled operation approval and independent native catalog scope.</remarks>
    internal Task<Outcome<FavoriteState>> WriteSelectedRegisteredFavoriteAsync(LibraryRecordScope scope, Guid operation, SetFavorite command,
        CancellationToken token) => OnLaneAsync(() => Transact<FavoriteState>(() =>
    {
        var loaded = ActiveRegisteredListener(scope, command.TrackId);
        if (loaded is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, FavoriteState>(loaded);
        var batchScope = new LibraryBatchScope(scope.LibraryId, scope.OriginInstanceId);
        if (operation == Guid.Empty || !WithBatchRepository(batch => batch.IsDirect(batchScope, operation)))
            return new Outcome<FavoriteState>.Invalid([new("registered-native-favorite-approval-unavailable")]);
        var intent = new LibraryRecordIntent.Favorite(command.TrackId, command.IsFavorite, command.ExpectedRevision);
        if (ReadRegisteredListenerOutbox(authority, operation) is { } prior)
            return prior.Delivery.Intent == intent ? SuccessRecord(new FavoriteState(command.TrackId, command.IsFavorite, prior.Delivery.LocalRevision, false))
                : RecordConflict<FavoriteState>("operation-intent-mismatch");
        var current = NativeFavorite(scope.LibraryId, command.TrackId);
        if (RegisteredFavoriteResolutionBlocksWrite(authority, command.TrackId))
            return RecordConflict<FavoriteState>("registered-native-favorite-resolution-in-progress", current.Revision);
        if (current.Revision != command.ExpectedRevision)
            return RecordConflict<FavoriteState>("stale-local-favorite", current.Revision);
        var revision = AdvanceLocalCatalogRevision(scope.LibraryId, current.Revision);
        return AcceptLocalRegisteredListener(authority, operation, revision, intent) ? SuccessRecord(new FavoriteState(command.TrackId, command.IsFavorite, revision, false)) :
            RecordConflict<FavoriteState>("registered-native-listener-local-readback-failed");
    }, token), token);

    /// <summary>Records an observed native play once, including when the Registered Host is disconnected.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation commits immutable history and its original outbox with the playback checkpoint.</remarks>
    private Outcome<RecordedPlay>? TryWriteSelectedRegisteredPlay(LibraryRecordScope scope, Guid operation, RecordPlay command)
    {
        if (standalone || database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(StoreId) is not null)
            return null;
        var selected = ReadSelectedRegisteredNativeReplica(scope.LibraryId, scope.OriginInstanceId);
        if (selected is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: var binding })
            return NativeBaselineFailure<SelectedRegisteredNativeReplica?, RecordedPlay>(selected);
        if (binding is null)
            return null;
        if (operation == Guid.Empty || command.PlayId == Guid.Empty || command.PlayedAtUtc.Offset != TimeSpan.Zero ||
            command.PlayedAtUtc.UtcTicks <= 0 || !NativeListenerTrackExists(scope.LibraryId, binding.Binding.LocalCatalogId, command.TrackId))
            return new Outcome<RecordedPlay>.Invalid([new("invalid-playback-history")]);

        var effect = new CatalogFeedChange(CatalogEntityKind.Play, CatalogEntityOperation.Upsert, command.PlayId,
            new ReplicaPlay(command.TrackId, command.PlayedAtUtc));
        var result = new RecordedPlay(command.PlayId, command.TrackId, command.PlayedAtUtc, false);
        if (ReadNativeListenerEdition(scope.LibraryId, CatalogEntityKind.Play, command.PlayId) is { } prior)
            return prior == effect ? SuccessRecord(result) : RecordConflict<RecordedPlay>("play-identity-mismatch");
        var version = AdvanceLocalCatalogRevision(scope.LibraryId, 0);
        if (IsRegisteredNativeReplicaRevoked(scope.LibraryId, binding.AgreementId, scope.OriginInstanceId))
            return ApplyCatalogChange(scope.LibraryId, version, effect) && ReadNativeListenerEdition(scope.LibraryId, effect.Kind, effect.RecordId) == effect
                ? SuccessRecord(result) : RecordConflict<RecordedPlay>("registered-native-listener-local-readback-failed");
        var authority = ActiveRegisteredListener(scope, command.TrackId);
        if (authority is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var current })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, RecordedPlay>(authority);
        var intent = new LibraryRecordIntent.Play(command.PlayId, command.TrackId, command.PlayedAtUtc);
        return AcceptLocalRegisteredListener(current, operation, version, intent) ? SuccessRecord(result) :
            RecordConflict<RecordedPlay>("registered-native-listener-local-readback-failed");
    }

    /// <summary>Reopens the exact locally accepted Registered baseline and stable native Item with the same owner transaction.</summary>
    private Outcome<RegisteredNativeEditAuthority> ActiveRegisteredListener(LibraryRecordScope scope, Guid track)
    {
        var loaded = ReadRegisteredNativeEditAuthority(scope.LibraryId, scope.OriginInstanceId);
        if (loaded is not Outcome<RegisteredNativeEditAuthority?>.Success { Value: var owned })
            return NativeBaselineFailure<RegisteredNativeEditAuthority?, RegisteredNativeEditAuthority>(loaded);
        return owned is not null && NativeListenerTrackExists(scope.LibraryId, owned.Binding.LocalCatalogId, track)
            ? SuccessRecord(owned) : new Outcome<RegisteredNativeEditAuthority>.Invalid([new("library-track-unavailable")]);
    }

    /// <summary>Writes exact owning sidecar state, reads it back, and records the immutable approved outbound listener edit.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories couples local proof and original operation to the current copy.</remarks>
    private bool AcceptLocalRegisteredListener(RegisteredNativeEditAuthority authority, Guid operation, long revision, LibraryRecordIntent intent)
    {
        var enrollment = authority.Access.Enrollment;
        var library = enrollment.LibraryId;
        var effect = intent switch
        {
            LibraryRecordIntent.Favorite favorite => FavoriteProjection(LibraryRecordIdentity.Favorite(library, favorite.TrackId), favorite.TrackId, favorite.IsFavorite),
            LibraryRecordIntent.Play play => new CatalogFeedChange(CatalogEntityKind.Play, CatalogEntityOperation.Upsert, play.PlayId, new ReplicaPlay(play.TrackId, play.PlayedAtUtc)),
            _ => null
        };
        if (effect is null || ReadRegisteredListenerOutbox(authority, operation) is not null)
            return false;
        var earlier = RegisteredListenerRows(authority);
        if (earlier.Where((entry, i) => entry.Delivery.Position != i + 1L).Any())
            return false;
        var predecessor = intent is LibraryRecordIntent.Favorite next ? earlier.LastOrDefault(entry => entry.Delivery.Intent is LibraryRecordIntent.Favorite previous &&
            previous.TrackId == next.TrackId && (entry.Delivery.LocalRevision == next.ExpectedRevision ||
                ReadRegisteredListenerAck(entry.Row)?.Record.RecordRevision == next.ExpectedRevision))?.Delivery.Operation.OperationId : null;
        var delivery = new RegisteredNativeListenerDelivery(new(library, enrollment.AgreementId, authority.Recipient, operation),
            authority.Binding.LocalCatalogId, authority.Access.SnapshotId, earlier.LongLength + 1, revision, intent, predecessor);
        if (RegisteredNativeListenerJson.Track(delivery) == Guid.Empty || !ApplyCatalogChange(library, revision, effect) ||
            ReadNativeListenerEdition(library, effect.Kind, effect.RecordId) != (effect.Operation == CatalogEntityOperation.Delete ? null : effect))
            return false;
        PendingRecords().Insert(new BsonDocument
        {
            ["_id"] = RegisteredListenerOutboxKey(authority, operation), ["CommandType"] = RegisteredListenerOutboxType, ["State"] = "Deliverable",
            ["LibraryId"] = library, ["AgreementId"] = enrollment.AgreementId, ["OriginInstanceId"] = authority.Recipient, ["OperationId"] = operation,
            [RegisteredListenerDeliveryField] = JsonSerializer.Serialize(delivery, RegisteredNativeListenerJson.Default.RegisteredNativeListenerDelivery)
        });
        return true;
    }

    private static string RegisteredListenerOutboxKey(RegisteredNativeEditAuthority scope, Guid operation) =>
        $"registered-native-listener/{scope.Access.Enrollment.LibraryId:N}/{scope.Access.Enrollment.AgreementId:N}/{scope.Recipient:N}/{operation:N}";

    private RegisteredListenerStored? ReadRegisteredListenerOutbox(RegisteredNativeEditAuthority scope, Guid operation)
    {
        var row = PendingRecords().FindById(RegisteredListenerOutboxKey(scope, operation));
        return row is null ? null : ParseRegisteredListenerRow(scope, row);
    }

    private RegisteredListenerStored[] RegisteredListenerRows(RegisteredNativeEditAuthority authority) => PendingRecords()
        .Find(Query.And(Query.EQ("LibraryId", authority.Access.Enrollment.LibraryId), Query.EQ("AgreementId", authority.Access.Enrollment.AgreementId),
            Query.EQ("OriginInstanceId", authority.Recipient))).Where(row => RegisteredRevocationText(row, "CommandType", RegisteredListenerOutboxType))
        .Select(row => ParseRegisteredListenerRow(authority, row)).OrderBy(entry => entry.Delivery.Position).ToArray();

    private static RegisteredListenerStored ParseRegisteredListenerRow(RegisteredNativeEditAuthority scope, BsonDocument row)
    {
        var delivery = ReadPersistedNativeRating(row[RegisteredListenerDeliveryField], RegisteredNativeListenerJson.Default.RegisteredNativeListenerDelivery);
        if (delivery is null || RegisteredNativeListenerJson.Track(delivery) == Guid.Empty ||
            !RegisteredRevocationText(row, "CommandType", RegisteredListenerOutboxType) ||
            !RegisteredRevocationText(row, "_id", RegisteredListenerOutboxKey(scope, delivery.Operation.OperationId)) ||
            delivery.Operation.LibraryId != scope.Access.Enrollment.LibraryId || delivery.Operation.AgreementId != scope.Access.Enrollment.AgreementId ||
            delivery.Operation.OriginInstanceId != scope.Recipient || delivery.SnapshotId != scope.Access.SnapshotId ||
            delivery.LocalCatalogId != scope.Binding.LocalCatalogId)
            throw new IOException("Invalid registered native listener receipt.");
        return new(row, delivery);
    }

    private static RegisteredNativeListenerReceipt? ReadRegisteredListenerAck(BsonDocument row) =>
        ReadPersistedNativeRating(row[RegisteredListenerAckField], RegisteredNativeListenerJson.Default.RegisteredNativeListenerReceipt);

    private sealed record RegisteredListenerStored(BsonDocument Row, RegisteredNativeListenerDelivery Delivery);
}
