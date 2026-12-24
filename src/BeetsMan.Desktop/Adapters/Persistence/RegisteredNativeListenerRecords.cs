using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Uses the selected Registered native replica's local library record owner and preserves the legacy catalog paths.</summary>
internal sealed class RegisteredNativeListenerRecords(LiteDbDesktopPlaylistStore store, LiteDbCatalogReader reader) : IRegisteredNativeListenerRecords
{
    private readonly ILibraryListenerRecords legacy = store;

    public Task<Outcome<FavoriteState>> ReadFavoriteAsync(LibraryRecordScope scope, Guid track, CancellationToken token) =>
        UseSelectedAsync(scope, () => store.ReadSelectedRegisteredFavoriteAsync(scope, track, token), () => legacy.ReadFavoriteAsync(scope, track, token), token);

    public Task<Outcome<ImmutableArray<RecordedPlay>>> ReadHistoryAsync(LibraryRecordScope scope, int limit, CancellationToken token) =>
        UseSelectedAsync(scope, () => legacy.ReadHistoryAsync(scope, limit, token), () => legacy.ReadHistoryAsync(scope, limit, token), token);

    public Task<Outcome<FavoriteState>> StageFavoriteAsync(LibraryRecordScope scope, Guid operation, SetFavorite command, CancellationToken token) =>
        UseSelectedAsync(scope, () => store.WriteSelectedRegisteredFavoriteAsync(scope, operation, command, token),
            () => legacy.StageFavoriteAsync(scope, operation, command, token), token);

    public Task<Outcome<RecordedPlay>> StagePlayAsync(LibraryRecordScope scope, Guid operation, RecordPlay command, CancellationToken token) =>
        UseSelectedAsync(scope, () => legacy.StagePlayAsync(scope, operation, command, token),
            () => legacy.StagePlayAsync(scope, operation, command, token), token);

    public Task<Outcome<RegisteredNativeListenerSelection?>> ReadNativeSelectionAsync(LibraryRecordScope scope, Guid track, CancellationToken token) =>
        UseSelectedAsync(scope, () => store.ReadRegisteredNativeListenerSelectionAsync(scope, track, token),
            () => Task.FromResult<Outcome<RegisteredNativeListenerSelection?>>(new Outcome<RegisteredNativeListenerSelection?>.Success(null)), token);

    /// <summary>Rejects a stale or unactivated Registered native selection before any legacy route can author a mutation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-local-review require durable approved scope and current Library selection.</remarks>
    private async Task<Outcome<T>> UseSelectedAsync<T>(LibraryRecordScope scope, Func<Task<Outcome<T>>> native, Func<Task<Outcome<T>>> projected,
        CancellationToken token)
    {
        var active = await store.ReadSelectedRegisteredNativeReplicaAsync(scope.LibraryId, scope.OriginInstanceId, token).ConfigureAwait(false);
        if (active is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: var selected })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedRegisteredNativeReplica?, T>(active);
        if (selected is not null)
            return reader.UsesNativeSelection(selected.Binding, selected.AgreementId, selected.SnapshotId)
                ? await native().ConfigureAwait(false) : new Outcome<T>.Conflict("native-registered-activation-changed", null);
        return reader.HasRegisteredNativeSelection ? new Outcome<T>.Conflict("native-registered-activation-changed", null) :
            await projected().ConfigureAwait(false);
    }
}
