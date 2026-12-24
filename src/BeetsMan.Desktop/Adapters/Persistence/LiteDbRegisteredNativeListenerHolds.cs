using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RegisteredListenerConflict = "RegisteredNativeListenerConflict";
    private sealed record RegisteredOrdinaryListenerGuard(bool Held, ImmutableHashSet<Guid> IgnoredFavorites);

    /// <summary>Protects approved local favorites and immutable plays before any ordinary Host changes are applied.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preflights all ordinary effects and durably retains competition at the exact Host position.</remarks>
    private Outcome<RegisteredOrdinaryListenerGuard> GuardRegisteredOrdinaryListeners(RegisteredNativeEditAuthority owner, CatalogFeedRevision revision)
    {
        var effects = revision.Changes.Where(change => change.Kind is CatalogEntityKind.Favorite or CatalogEntityKind.Play).ToArray();
        if (effects.Length == 0)
            return new Outcome<RegisteredOrdinaryListenerGuard>.Success(new(false, ImmutableHashSet<Guid>.Empty));
        var ignored = ImmutableHashSet.CreateBuilder<Guid>();
        var outstanding = OutstandingRegisteredFavorites(owner, revision.Revision);
        var library = owner.Access.Enrollment.LibraryId;
        foreach (var effect in effects)
        {
            if (RegisteredFavoriteWasResolved(owner, revision.Revision, revision.OperationId, revision.OriginInstanceId, effect))
            {
                ignored.Add(effect.RecordId);
                continue;
            }
            var preceding = outstanding.FirstOrDefault(item => item.Delivery.Intent is LibraryRecordIntent.Favorite favorite &&
                LibraryRecordIdentity.Favorite(library, favorite.TrackId) == effect.RecordId);
            var current = ReadNativeListenerEdition(library, effect.Kind, effect.RecordId);
            if (preceding?.Delivery.Intent is LibraryRecordIntent.Favorite local && local.ExpectedRevision == revision.Revision)
            {
                ignored.Add(effect.RecordId);
                continue;
            }
            if (preceding is null && (effect.Kind != CatalogEntityKind.Play || current is null || current == effect))
                continue;
            var held = HoldRegisteredListenerConflict(owner, revision.Revision, revision.OperationId, revision.OriginInstanceId,
                effect, current, preceding?.Delivery, publication: null);
            return held is Outcome<bool>.Success ? new Outcome<RegisteredOrdinaryListenerGuard>.Success(new(true, ImmutableHashSet<Guid>.Empty)) :
                NativeBaselineFailure<bool, RegisteredOrdinaryListenerGuard>(held);
        }
        return new Outcome<RegisteredOrdinaryListenerGuard>.Success(new(false, ignored.ToImmutable()));
    }

    /// <summary>Reads accepted local favorites with no acknowledgment at or before the offered Host position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps earlier Host predecessors distinct from unacknowledged local commits.</remarks>
    private RegisteredListenerStored[] OutstandingRegisteredFavorites(RegisteredNativeEditAuthority owner, long position) =>
        RegisteredListenerRows(owner).Where(item => item.Delivery.Intent is LibraryRecordIntent.Favorite &&
            (ReadRegisteredListenerAck(item.Row) is not { } receipt || receipt.Record.FeedRevision > position)).ToArray();

    /// <summary>Retains the independently stored local and authenticated Host listener editions in the current replica.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-repositories prevent overwrites, false cursor progress, and silent conflict substitution.</remarks>
    private Outcome<bool> HoldRegisteredListenerConflict(RegisteredNativeEditAuthority owner, long position, Guid operation, Guid origin,
        CatalogFeedChange offered, CatalogFeedChange? current, RegisteredNativeListenerDelivery? localDelivery, RegisteredNativeListenerPublication? publication)
    {
        var access = owner.Access;
        var library = access.Enrollment.LibraryId;
        var agreement = access.Enrollment.AgreementId;
        var key = RegisteredListenerHoldId(owner, position, offered.RecordId);
        var row = new BsonDocument
        {
            ["_id"] = key, ["LibraryId"] = library, ["AgreementId"] = agreement, ["OriginInstanceId"] = owner.Recipient,
            ["OperationId"] = operation, ["StableEntityId"] = offered.RecordId, ["CommandType"] = RegisteredListenerConflict,
            ["State"] = "Conflicted",
            ["Payload"] = new BsonDocument
            {
                ["Version"] = 1, ["SnapshotId"] = access.SnapshotId, ["LocalCatalogId"] = access.LocalCatalogId,
                ["HostPosition"] = position, ["HostOriginInstanceId"] = origin, ["HostIsFavorite"] = offered.Operation == CatalogEntityOperation.Upsert,
                ["Local"] = current is null ? BsonValue.Null : ProjectCatalogDocument(library, position, current),
                ["Effect"] = ProjectCatalogDocument(library, position, offered),
                ["LocalDelivery"] = localDelivery is null ? BsonValue.Null : new BsonValue(JsonSerializer.Serialize(localDelivery,
                    RegisteredNativeListenerJson.Default.RegisteredNativeListenerDelivery)),
                ["Publication"] = publication is null ? BsonValue.Null : new BsonValue(JsonSerializer.Serialize(publication,
                    RegisteredNativeListenerJson.Default.RegisteredNativeListenerPublication))
            }
        };
        var pending = PendingRecords();
        if (pending.FindById(key) is null)
            pending.Insert(row);
        return pending.FindById(key) is { } saved && saved.Equals(row) ? SuccessRecord(false) :
            RecordConflict<bool>("registered-native-listener-held-effect-changed", owner.Position);
    }

    /// <summary>Scopes retained conflict evidence to its local recipient and exact Host feed position.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories prevents reused owner slots across agreements.</remarks>
    private static string RegisteredListenerHoldId(RegisteredNativeEditAuthority owner, long position, Guid record) =>
        FormattableString.Invariant($"registered-native-listener/{owner.Access.Enrollment.LibraryId:N}/{owner.Access.Enrollment.AgreementId:N}/{owner.Recipient:N}/held/{position}/{record:N}");
}
