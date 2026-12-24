using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

internal sealed record PreparedRegisteredFavoriteResolution(SubmitRegisteredNativeFavoriteResolution Request, RegisteredNativeFavoriteResolutionReceipt? Receipt);

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string FavoriteResolutionRequest = "FavoriteResolutionRequest";
    private const string FavoriteResolutionReceipt = "FavoriteResolutionReceipt";
    private const string ListenerResolvedProof = "ListenerResolvedProof";

    /// <summary>Reads the exact independent evidence without acknowledging or advancing the held feed position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains approved local intent through reconnect and restart.</remarks>
    internal Task<Outcome<RegisteredNativeFavoriteConflict?>> ReadRegisteredFavoriteConflictAsync(RegisteredNativeEditAuthority requested, CancellationToken token) =>
        OnLaneAsync<RegisteredNativeFavoriteConflict?>(() =>
        {
            var scope = CheckRegisteredNativeEditAuthority(requested);
            return scope is Outcome<RegisteredNativeEditAuthority>.Success { Value: var current }
                ? SuccessRecord(ReadHeldRegisteredFavorite(current)?.Conflict)
                : NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativeFavoriteConflict?>(scope);
        }, token);

    /// <summary>Pins the exact approved decision before any Host exchange.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and ac-local-review reject an altered, stale, or second decision while delivery is uncertain.</remarks>
    internal Task<Outcome<PreparedRegisteredFavoriteResolution>> PrepareRegisteredFavoriteResolutionAsync(RegisteredNativeEditAuthority requested,
        ResolveRegisteredNativeFavoriteConflict command, Guid operation, CancellationToken token) => OnLaneAsync(() => Transact<PreparedRegisteredFavoriteResolution>(() =>
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var current })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, PreparedRegisteredFavoriteResolution>(scope);
        var row = PendingRecords().FindById(RegisteredListenerHoldId(current, command.Expected.HostPosition,
            LibraryRecordIdentity.Favorite(current.Access.Enrollment.LibraryId, command.Expected.TrackId)));
        var prepared = ReadPreparedRegisteredFavorite(current, row);
        if (prepared is not null)
            return prepared.Request.Expected == command.Expected && prepared.Request.Choice == command.Choice
                ? SuccessRecord(prepared) : RecordConflict<PreparedRegisteredFavoriteResolution>("registered-native-favorite-resolution-changed", current.Position);
        var held = ReadHeldRegisteredFavorite(current);
        if (held is null || held.Conflict != command.Expected)
            return RecordConflict<PreparedRegisteredFavoriteResolution>("registered-native-favorite-review-changed", current.Position);
        var request = new SubmitRegisteredNativeFavoriteResolution(current.Access, operation, held.Local, command.Expected, command.Choice);
        if (!RegisteredNativeFavoriteResolutionJson.Valid(request))
            return new Outcome<PreparedRegisteredFavoriteResolution>.Invalid([new("registered-native-favorite-resolution-invalid")]);
        held.Row[FavoriteResolutionRequest] = JsonSerializer.Serialize(request,
            RegisteredNativeFavoriteResolutionJson.Default.SubmitRegisteredNativeFavoriteResolution);
        return PendingRecords().Update(held.Row) ? SuccessRecord(new PreparedRegisteredFavoriteResolution(request, null)) :
            new Outcome<PreparedRegisteredFavoriteResolution>.DependencyFailure("registered-native-favorite-resolution-prepare-failed", true);
    }, token), token);

    /// <summary>Recovers the same approved request after loss of its response or process restart.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation resubmits only the exact prepared decision under current authority.</remarks>
    internal Task<Outcome<PreparedRegisteredFavoriteResolution?>> ReadPreparedRegisteredFavoriteResolutionAsync(RegisteredNativeEditAuthority requested,
        CancellationToken token) => OnLaneAsync<PreparedRegisteredFavoriteResolution?>(() =>
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var current })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, PreparedRegisteredFavoriteResolution?>(scope);
        var held = ReadHeldRegisteredFavorite(current);
        return SuccessRecord(ReadPreparedRegisteredFavorite(current, held?.Row));
    }, token);

    /// <summary>Applies the exact Host result and acknowledges the ordered local delivery together.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories retains the original proof before normal ordered feed replay can advance.</remarks>
    internal Task<Outcome<RegisteredNativeFavoriteResolutionReceipt>> CompleteRegisteredFavoriteResolutionAsync(RegisteredNativeEditAuthority requested,
        SubmitRegisteredNativeFavoriteResolution request, RegisteredNativeFavoriteResolutionReceipt receipt, CancellationToken token) =>
        OnLaneAsync(() => Transact<RegisteredNativeFavoriteResolutionReceipt>(() =>
        {
            var scope = CheckRegisteredNativeEditAuthority(requested);
            if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var current })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativeFavoriteResolutionReceipt>(scope);
            var library = current.Access.Enrollment.LibraryId;
            var record = LibraryRecordIdentity.Favorite(library, request.Expected.TrackId);
            var hold = PendingRecords().FindById(RegisteredListenerHoldId(current, request.Expected.HostPosition, record));
            var prepared = ReadPreparedRegisteredFavorite(current, hold);
            if (prepared is null || request != prepared.Request || !RegisteredNativeFavoriteResolutionJson.IsReceipt(request, receipt))
                return RecordConflict<RegisteredNativeFavoriteResolutionReceipt>("registered-native-favorite-resolution-receipt-changed", current.Position);
            if (prepared.Receipt is { } prior)
                return prior == receipt ? SuccessRecord(prior) :
                    RecordConflict<RegisteredNativeFavoriteResolutionReceipt>("registered-native-favorite-resolution-receipt-changed", current.Position);
            if (ReadHeldRegisteredFavorite(current) is not { } held || held.Conflict != request.Expected ||
                ReadRegisteredListenerOutbox(current, request.Local.Operation.OperationId) is not { } local)
                return RecordConflict<RegisteredNativeFavoriteResolutionReceipt>("registered-native-favorite-review-changed", current.Position);
            var acknowledged = RecordRegisteredListenerAck(current, request.Local, receipt.LocalReceipt);
            if (acknowledged is not Outcome<bool>.Success)
                return NativeBaselineFailure<bool, RegisteredNativeFavoriteResolutionReceipt>(acknowledged);
            var effect = FavoriteProjection(record, request.Expected.TrackId, receipt.IsFavorite);
            var revision = receipt.LocalReceipt.Record.RecordRevision;
            CatalogProjectionTable(effect.Kind).Upsert(ProjectCatalogDocument(library, revision, effect, retainedRecord: true));
            var readback = NativeFavorite(library, request.Expected.TrackId);
            var encodedReceipt = JsonSerializer.Serialize(receipt, RegisteredNativeFavoriteResolutionJson.Default.RegisteredNativeFavoriteResolutionReceipt);
            var pending = PendingRecords();
            var original = pending.FindById(local.Row["_id"]);
            if (original is null || readback.IsFavorite != receipt.IsFavorite || readback.Revision != revision)
                return new Outcome<RegisteredNativeFavoriteResolutionReceipt>.DependencyFailure("registered-native-favorite-resolution-readback-failed", true);
            original[ListenerResolvedProof] = encodedReceipt;
            held.Row[FavoriteResolutionReceipt] = encodedReceipt;
            held.Row["State"] = "Resolved";
            return pending.Update(original) && pending.Update(held.Row) ? SuccessRecord(receipt) :
                new Outcome<RegisteredNativeFavoriteResolutionReceipt>.DependencyFailure("registered-native-favorite-resolution-readback-failed", true);
        }, token), token);

    /// <summary>Verifies that the exact resolved conflict covers this single effect before continuing the regular ordered page.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation skips no unrelated ordinary effect and rechecks exact Host placement.</remarks>
    private bool RegisteredFavoriteWasResolved(RegisteredNativeEditAuthority authority, long position, Guid operation, Guid origin, CatalogFeedChange offered)
    {
        if (offered.Kind != CatalogEntityKind.Favorite)
            return false;
        var row = PendingRecords().FindById(RegisteredListenerHoldId(authority, position, offered.RecordId));
        return ReadPreparedRegisteredFavorite(authority, row) is { Receipt: { } receipt } && receipt.Expected.HostPosition == position &&
            receipt.Expected.HostOperationId == operation && receipt.Expected.HostOriginInstanceId == origin &&
            receipt.Expected.HostIsFavorite == (offered.Operation == CatalogEntityOperation.Upsert) &&
            offered == FavoriteProjection(offered.RecordId, receipt.Expected.TrackId, receipt.Expected.HostIsFavorite);
    }

    /// <summary>Blocks superseding an in-flight explicitly reviewed favorite until the exact Host receipt is durable.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review stabilizes the local before edition across the authenticated approval exchange.</remarks>
    private bool RegisteredFavoriteResolutionBlocksWrite(RegisteredNativeEditAuthority authority, Guid track) =>
        ReadHeldRegisteredFavorite(authority) is { } held && held.Conflict.TrackId == track &&
        ReadPreparedRegisteredFavorite(authority, held.Row) is { Receipt: null };

    /// <summary>Reopens the retained conflict only while the original local approval and accepted favorite still match.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation pins the exact held position, snapshot, and local owner.</remarks>
    private HeldRegisteredFavorite? ReadHeldRegisteredFavorite(RegisteredNativeEditAuthority authority)
    {
        if (authority.Position == long.MaxValue)
            return null;
        var position = authority.Position + 1;
        var row = PendingRecords().Find(Query.And(Query.EQ("LibraryId", authority.Access.Enrollment.LibraryId), Query.EQ("OriginInstanceId", authority.Recipient)))
            .Where(row => RegisteredRevocationText(row, "CommandType", RegisteredListenerConflict) && RegisteredRevocationText(row, "State", "Conflicted") &&
                row["Payload"].IsDocument && row["Payload"]["HostPosition"].AsInt64 == position && NativeBaselineGuid(row["AgreementId"], authority.Access.Enrollment.AgreementId))
            .FirstOrDefault(row => row["Payload"]["LocalDelivery"].IsString);
        if (row is null || !row["Payload"].IsDocument || row["Payload"].AsDocument is not { } proof ||
            !NativeBaselineGuid(proof["SnapshotId"], authority.Access.SnapshotId) || !NativeBaselineGuid(proof["LocalCatalogId"], authority.Access.LocalCatalogId) ||
            !row["OperationId"].IsGuid || !proof["HostOriginInstanceId"].IsGuid || !proof["HostIsFavorite"].IsBoolean ||
            ReadPersistedNativeRating(proof["LocalDelivery"], RegisteredNativeListenerJson.Default.RegisteredNativeListenerDelivery)
                is not { Intent: LibraryRecordIntent.Favorite favorite } delivery ||
            ReadRegisteredListenerOutbox(authority, delivery.Operation.OperationId) is not { } pending ||
            ReadRegisteredListenerAck(pending.Row) is not null || RegisteredNativeListenerJson.Digest(pending.Delivery) != RegisteredNativeListenerJson.Digest(delivery))
            return null;
        var library = authority.Access.Enrollment.LibraryId;
        var record = LibraryRecordIdentity.Favorite(library, favorite.TrackId);
        var current = NativeFavorite(library, favorite.TrackId);
        if (!RegisteredRevocationText(row, "_id", RegisteredListenerHoldId(authority, position, record)) ||
            current.Revision != delivery.LocalRevision || current.IsFavorite != favorite.IsFavorite)
            return null;
        return new(new(delivery.Operation, delivery.LocalCatalogId, delivery.SnapshotId, favorite.TrackId, proof["HostOriginInstanceId"].AsGuid,
            row["OperationId"].AsGuid, position, proof["HostIsFavorite"].AsBoolean, favorite.IsFavorite, RegisteredNativeListenerJson.Digest(delivery)), delivery, row);
    }

    /// <summary>Verifies the stored exact decision and optional receipt under the current Registered proof.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories requires the resolution and approved digest to survive replay together.</remarks>
    private static PreparedRegisteredFavoriteResolution? ReadPreparedRegisteredFavorite(RegisteredNativeEditAuthority authority, BsonDocument? row)
    {
        if (row is null || !RegisteredRevocationText(row, "CommandType", RegisteredListenerConflict) ||
            ReadPersistedNativeRating(row[FavoriteResolutionRequest], RegisteredNativeFavoriteResolutionJson.Default.SubmitRegisteredNativeFavoriteResolution)
                is not { } request || request.Access != authority.Access || request.Expected.LocalOperation.OriginInstanceId != authority.Recipient ||
            !RegisteredNativeFavoriteResolutionJson.Valid(request))
            return null;
        var receipt = ReadPersistedNativeRating(row[FavoriteResolutionReceipt], RegisteredNativeFavoriteResolutionJson.Default.RegisteredNativeFavoriteResolutionReceipt);
        if (receipt is null && RegisteredRevocationText(row, "State", "Conflicted"))
            return new(request, null);
        return RegisteredRevocationText(row, "State", "Resolved") && RegisteredNativeFavoriteResolutionJson.IsReceipt(request, receipt)
            ? new(request, receipt) : null;
    }

    private sealed record HeldRegisteredFavorite(RegisteredNativeFavoriteConflict Conflict, RegisteredNativeListenerDelivery Local, BsonDocument Row);
}
