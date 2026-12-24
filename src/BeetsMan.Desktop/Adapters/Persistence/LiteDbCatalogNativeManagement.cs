using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Routes native reads and reviewed effects through the selected local Library owner.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query, ac-bulk-review and ac-inspection share the existing catalog activation, result and selection owners.</remarks>
public sealed partial class LiteDbCatalogReader : INativeCatalogReadScopeResolver, INativeManagementOwnerResolver, INativeMusicGridResultOwner
{
    /// <inheritdoc />
    async Task<Outcome<NativeLibraryBinding>> INativeCatalogReadScopeResolver.ResolveAsync(RequestContext context, CancellationToken token)
    {
        var result = await ResolveManagementOwnerAsync(context, writable: false, token).ConfigureAwait(false);
        return result is Outcome<NativeManagementCatalogOwner>.Success { Value.Binding: var binding }
            ? new Outcome<NativeLibraryBinding>.Success(binding)
            : LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeManagementCatalogOwner, NativeLibraryBinding>(result);
    }

    /// <inheritdoc />
    Task<Outcome<NativeManagementCatalogOwner>> INativeManagementOwnerResolver.ResolveAsync(RequestContext context, bool writable,
        CancellationToken token) => ResolveManagementOwnerAsync(context, writable, token);

    /// <summary>Resolves standalone, Registered or Direct authority for the active projection.</summary>
    /// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract fences native reads and effects against the current local binding even while offline.</remarks>
    private async Task<Outcome<NativeManagementCatalogOwner>> ResolveManagementOwnerAsync(RequestContext context, bool writable,
        CancellationToken token)
    {
        if (batchScope is not { } scope || context.OriginInstanceId != scope.OriginInstanceId ||
            context.CorrelationId == Guid.Empty || context.DirectCatalog != scope.NativeDirectCatalog)
            return new Outcome<NativeManagementCatalogOwner>.Invalid([new("native-management-origin-invalid")]);
        var active = Volatile.Read(ref nativeCatalog);
        if (scope.NativeDirectCatalog is { } direct)
        {
            var selected = await store.ReadDirectNativeCatalogAsync(direct, writable, token).ConfigureAwait(false);
            if (selected is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var owner })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedDirectNativeCatalog?, NativeManagementCatalogOwner>(selected);
            if (owner is null || owner.LocalInstanceId != scope.OriginInstanceId ||
                active is not null && (owner.Binding != active.Rows.Binding || owner.SnapshotId != active.Snapshot || direct.AgreementId != active.Agreement))
                return ChangedManagementOwner(active);
            return new Outcome<NativeManagementCatalogOwner>.Success(new(owner.Binding, owner.LocalInstanceId, direct.AgreementId, owner.SnapshotId));
        }
        if (active is null)
            return new Outcome<NativeManagementCatalogOwner>.DependencyFailure("native-management-catalog-unavailable", true);

        var binding = active.Rows.Binding;
        if (active.Agreement is { } agreement)
        {
            var selected = await store.ReadSelectedRegisteredNativeReplicaAsync(scope.LibraryId, scope.OriginInstanceId, token)
                .ConfigureAwait(false);
            if (selected is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: var owner })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedRegisteredNativeReplica?, NativeManagementCatalogOwner>(selected);
            if (owner is null || owner.Binding != binding || owner.AgreementId != agreement || owner.SnapshotId != active.Snapshot)
                return ChangedManagementOwner(active);
            if (writable)
            {
                var allowed = await store.CheckNativeReplicaTagEditAsync(scope, agreement, binding.LocalCatalogId, token).ConfigureAwait(false);
                if (allowed is not Outcome<bool>.Success { Value: true })
                    return allowed is Outcome<bool>.Success
                        ? new Outcome<NativeManagementCatalogOwner>.Invalid([new("native-management-write-unavailable")])
                        : LiteDbDesktopPlaylistStore.DirectCatalogFailure<bool, NativeManagementCatalogOwner>(allowed);
            }
        }
        else
        {
            var selected = await ((INativeLibraryBindingStore)store).ReadNativeLibraryBindingAsync(binding.ProfileId, token).ConfigureAwait(false);
            if (selected is not Outcome<NativeLibraryBinding?>.Success { Value: var owner })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeLibraryBinding?, NativeManagementCatalogOwner>(selected);
            if (owner != binding)
                return ChangedManagementOwner(active);
        }

        var latest = Volatile.Read(ref nativeCatalog);
        return latest is not null && latest.Rows.Binding == binding && latest.Agreement == active.Agreement && latest.Snapshot == active.Snapshot
            ? new Outcome<NativeManagementCatalogOwner>.Success(new(binding, scope.OriginInstanceId, active.Agreement, active.Snapshot))
            : ChangedManagementOwner(active);
    }

    /// <inheritdoc />
    Guid INativeMusicGridResultOwner.BeginOpen(OpenNativeMusicGrid request, RequestContext context) =>
        musicGrid.BeginOpen(request.SurfaceId, context.OriginInstanceId);

    /// <inheritdoc />
    Task<Outcome<MusicGridResult>> INativeMusicGridResultOwner.OpenAsync(NativeLibraryBinding binding, OpenNativeMusicGrid request,
        NativeCatalogQueryReadback readback, RequestContext context, Guid attempt, CancellationToken token)
    {
        var category = request.Kind == NativeEntityKind.Album ? CatalogCategory.Albums : CatalogCategory.Tracks;
        var gridRequest = new OpenMusicGrid(request.SurfaceId, category, new(), request.DisplaySort ?? new(CatalogSortKey.Title), request.InitialCount);
        if (!MusicGridCatalogIndex.IsValid(gridRequest) || readback.Kind != request.Kind)
            return Task.FromResult<Outcome<MusicGridResult>>(new Outcome<MusicGridResult>.Invalid([new("native-grid-query-invalid")]));

        return store.ReadAsync(database =>
        {
            var active = Volatile.Read(ref nativeCatalog);
            if (active is null || active.Rows.Binding != binding)
                return new Outcome<MusicGridResult>.Conflict("native-management-owner-changed", binding.Revision);

            var local = ReadLocalMaintenance(context.OriginInstanceId);
            var documents = ReadCatalogDocuments(database, local, active);
            var rows = MaterializeNativeGrid(readback, active.Rows.NativeRecords, documents, category, request.DisplaySort, token);
            if (rows.IsDefault)
                return new Outcome<MusicGridResult>.Conflict("native-grid-projection-changed", binding.Revision);
            var opened = musicGrid.Open(gridRequest, context.OriginInstanceId, attempt, GridRevision(database, local, active), isOffline(), rows, [],
                Availability(active), token);
            return opened is Outcome<MusicGridResult>.Success { Value: var result }
                ? new Outcome<MusicGridResult>.Success(result with { NativeQuery = new(request.Kind, request.Terms) { DisplaySort = request.DisplaySort } })
                : opened;
        }, token);
    }

    /// <summary>Materializes the ordered stock query through the active native mappings and the shared grid row projection.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and ac-bulk-review preserve stock order unless sorted explicitly, and every selected Album member.</remarks>
    private static ImmutableArray<IndexedMusicGridRow> MaterializeNativeGrid(NativeCatalogQueryReadback readback,
        ImmutableArray<NativeReplicaBaselineEntry> records, CatalogDocuments documents, CatalogCategory category, CatalogSort? displaySort,
        CancellationToken token)
    {
        var available = records.ToDictionary(entry => (entry.Record.Kind, entry.Record.NativeKey));
        var rows = new List<(Row Projection, IndexedMusicGridRow Indexed)>(readback.Matches.Length);
        foreach (var match in readback.Matches)
        {
            token.ThrowIfCancellationRequested();
            if (match is not { Entity: { } entity, AlbumItems: not null } || entity.Kind != readback.Kind ||
                !available.TryGetValue((entity.Kind, entity.NativeKey), out var mapped) ||
                !SameNativeEntityProjection(mapped.Record, entity))
                return default;
            var isTrack = category == CatalogCategory.Tracks;
            if (isTrack && !documents.IncludesTrack(mapped.StableEntityId))
                continue;
            if (documents.Lookup(category, mapped.StableEntityId) is not { } document)
                return default;
            var projected = Project(documents, category, document);
            var value = Materialize(documents, category, projected, static (_, _) => TrackAvailability.Unknown);
            if (!isTrack)
            {
                var members = ImmutableArray.CreateBuilder<Guid>(match.AlbumItems.Length);
                var seen = new HashSet<long>();
                foreach (var item in match.AlbumItems)
                {
                    token.ThrowIfCancellationRequested();
                    if (item is null || !available.TryGetValue((NativeEntityKind.Item, item.NativeKey), out var member) ||
                        member.StableAlbumId != mapped.StableEntityId || !seen.Add(item.NativeKey) ||
                        !string.Equals(member.Record.IdentityDigest, item.IdentityDigest, StringComparison.Ordinal))
                        return default;
                    if (documents.IncludesTrack(member.StableEntityId))
                        members.Add(member.StableEntityId);
                }
                value = value with { TrackIds = members.ToImmutable() };
            }
            else if (match.AlbumItems.Length != 0)
                return default;
            rows.Add((projected, new(new(new(mapped.StableEntityId), value), isTrack, isTrack ? entity.RelativeAudioPath : null)));
        }
        var ordered = displaySort is null ? rows : OrderProjectedRows(rows, static row => row.Projection, category, displaySort);
        return [.. ordered.Select(row => row.Indexed)];
    }

    /// <summary>Compares the native row identity and values projected directly onto a music surface.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query rejects a stale local projection if stock beets returns a changed row.</remarks>
    private static bool SameNativeEntityProjection(NativeEntityRecord first, NativeEntityRecord second) =>
        first with { Fields = Array.Empty<NativeField>() } == second with { Fields = Array.Empty<NativeField>() };

    /// <summary>Reports a changed owner without disclosing another binding.</summary>
    private static Outcome<NativeManagementCatalogOwner> ChangedManagementOwner(NativeCatalogState? active) =>
        new Outcome<NativeManagementCatalogOwner>.Conflict("native-management-owner-changed", active?.Rows.Binding.Revision);

    /// <summary>Reports the active native projection loaded by a scoped explicit refresh.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write confines refresh results to the verified selected library.</remarks>
    internal Outcome<NativeLibraryActivation> ReadActiveManagementActivation(NativeLibraryBinding binding) =>
        Volatile.Read(ref nativeCatalog) is { } current && current.Rows.Binding == binding
            ? new Outcome<NativeLibraryActivation>.Success(new(binding, false, true, current.Rows.Tracks.Count, current.Rows.Albums.Count))
            : new Outcome<NativeLibraryActivation>.Conflict("native-library-binding-changed", binding.Revision);
}
