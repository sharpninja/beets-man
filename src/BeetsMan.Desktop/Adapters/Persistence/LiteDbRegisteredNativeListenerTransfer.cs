using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Returns the next durable listener edit under the same current authenticated snapshot.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation allows replay after interruption without republishing the local effect.</remarks>
    internal Task<Outcome<RegisteredNativeListenerDelivery?>> ReadRegisteredNativeListenerOutboundAsync(RegisteredNativeEditAuthority requested, CancellationToken token) =>
        OnLaneAsync<RegisteredNativeListenerDelivery?>(() =>
        {
            var scope = CheckRegisteredNativeEditAuthority(requested);
            if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var current })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativeListenerDelivery?>(scope);
            var next = RegisteredListenerRows(current).FirstOrDefault(item => ReadRegisteredListenerAck(item.Row) is null);
            return SuccessRecord(next?.Delivery);
        }, token);

    /// <summary>Stores the typed original listener delivery receipt after the Host's verified acceptance.</summary>
    internal Task<Outcome<bool>> AcknowledgeRegisteredNativeListenerAsync(RegisteredNativeEditAuthority requested, RegisteredNativeListenerDelivery delivery,
        RegisteredNativeListenerReceipt receipt, CancellationToken token) => OnLaneAsync(() => Transact(() =>
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        return scope is Outcome<RegisteredNativeEditAuthority>.Success { Value: var current } ? RecordRegisteredListenerAck(current, delivery, receipt) :
            NativeBaselineFailure<RegisteredNativeEditAuthority, bool>(scope);
    }, token), token);

    /// <summary>Applies or verifies one exact owned listener effect in the transaction advancing the shared registered cursor.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation protects immutable plays and preserves unapplied conflicting favorites.</remarks>
    private Outcome<bool> ApplyRegisteredNativeListenerPublication(RegisteredNativeEditAuthority authority, RegisteredNativeListenerPublication publication)
    {
        var offered = publication.Delivery;
        var record = publication.Receipt.Record;
        var effect = publication.Effect;
        var library = authority.Access.Enrollment.LibraryId;
        var track = RegisteredNativeListenerJson.Track(offered);
        if (!RegisteredNativeListenerJson.IsReceipt(offered, publication.Receipt) || !NativeListenerTrackExists(library, authority.Binding.LocalCatalogId, track))
            return RecordConflict<bool>("registered-native-listener-scope-conflict", authority.Position);

        var authored = offered.Operation.OriginInstanceId == authority.Recipient;
        if (!authored && RegisteredFavoriteWasResolved(authority, record.FeedRevision, record.OperationId, record.OriginInstanceId, effect))
            return SuccessRecord(true);
        if (authored)
        {
            var recorded = RecordRegisteredListenerAck(authority, offered, publication.Receipt);
            if (recorded is not Outcome<bool>.Success)
                return recorded;
            if (ReadRegisteredListenerOutbox(authority, offered.Operation.OperationId) is { } original &&
                ReadPersistedNativeRating(original.Row[ListenerResolvedProof],
                    RegisteredNativeFavoriteResolutionJson.Default.RegisteredNativeFavoriteResolutionReceipt) is { } resolved &&
                resolved.LocalReceipt == publication.Receipt)
                return SuccessRecord(true);
        }
        var prior = ReadNativeListenerEdition(library, effect.Kind, effect.RecordId);
        var expected = effect.Operation == CatalogEntityOperation.Delete ? null : effect;
        if (effect.Kind == CatalogEntityKind.Play && prior is not null && prior != effect)
            return HoldRegisteredListenerConflict(authority, record.FeedRevision, record.OperationId, record.OriginInstanceId,
                effect, prior, localDelivery: null, publication);
        if (effect.Kind == CatalogEntityKind.Favorite)
        {
            var favorite = NativeFavorite(library, track);
            var outstanding = !authored ? OutstandingRegisteredFavorites(authority, record.FeedRevision).FirstOrDefault(item =>
                item.Delivery.Intent is LibraryRecordIntent.Favorite pending && pending.TrackId == track) : null;
            if (outstanding?.Delivery.Intent is LibraryRecordIntent.Favorite local)
                return local.ExpectedRevision == record.RecordRevision ? SuccessRecord(true) :
                    HoldRegisteredListenerConflict(authority, record.FeedRevision, record.OperationId, record.OriginInstanceId,
                        effect, prior, outstanding.Delivery, publication);
            if (authored && favorite.Revision > offered.LocalRevision)
                return SuccessRecord(true);
        }
        var revision = authored ? Math.Max(record.RecordRevision, offered.LocalRevision) : record.RecordRevision;
        return ApplyCatalogChange(library, revision, effect) && ReadNativeListenerEdition(library, effect.Kind, effect.RecordId) == expected
            ? SuccessRecord(true) : RecordConflict<bool>("registered-native-listener-owner-readback-failed", authority.Position);
    }

    private Outcome<bool> RecordRegisteredListenerAck(RegisteredNativeEditAuthority authority, RegisteredNativeListenerDelivery offered,
        RegisteredNativeListenerReceipt receipt)
    {
        var current = ReadRegisteredListenerOutbox(authority, offered.Operation.OperationId);
        if (current is null || !RegisteredNativeListenerJson.IsReceipt(offered, receipt) ||
            !RegisteredNativeListenerJson.IsReceipt(current.Delivery, receipt))
            return RecordConflict<bool>("registered-native-listener-receipt-mismatch", authority.Position);
        if (ReadRegisteredListenerAck(current.Row) is { } recorded)
            return recorded == receipt ? SuccessRecord(true) : RecordConflict<bool>("registered-native-listener-receipt-changed", authority.Position);
        current.Row[RegisteredListenerAckField] = JsonSerializer.Serialize(receipt, RegisteredNativeListenerJson.Default.RegisteredNativeListenerReceipt);
        return PendingRecords().Update(current.Row) ? SuccessRecord(true) : new Outcome<bool>.DependencyFailure("registered-native-listener-receipt-write-failed", true);
    }
}
