using System.Collections.Concurrent;
using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Dispatches ordinary library requests to the explicitly selected, verified direct catalog.</summary>
/// <remarks>2026-11-30: Keep the personal catalog separate from shared normal commands for FR-PEERSYNC-001#ac-committed-records.</remarks>
/// <remarks>2026-11-30: Select the shared Library browse and availability handlers for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal sealed class DirectPeerCatalogDispatcher(RequestDispatcher primary, LiteDbDesktopPlaylistStore store, Guid origin, string musicRoot,
    DirectNativeCatalogViews? native = null) : IRequestDispatcher
{
    private readonly ConcurrentDictionary<DirectPeerCatalogTarget, SelectedRoutes> shared = new();
    private readonly LocalCatalogMedia media = new(musicRoot);

    /// <inheritdoc />
    public Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> command, CommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command is KeepDirectNativePeerMetadata or KeepDirectNativeLocalMetadata or ResolveDirectNativeAppRecordConflict or ResolveDirectNativeRatingConflict)
            return primary.SendAsync(command, context, cancellationToken);
        // 2026-12-29: Track Details admits the exact readable owner, then independently authorizes its nested native tag edit for FR-PLAYBACKPROFILE-001#ac-track-details.
        return context.Request.DirectCatalog is { } target
            ? RouteAsync(target, context.Request, command.GetType(), command.GetType() != typeof(RevertLibraryBatch) &&
                command is not (LoadPlaylistQueue or LoadNativeAlbumQueue or ReturnToManualQueue or PlayQueueEntry or SetQueueOccurrenceCheck or
                    PlayRecordingVersion or DecideRecordingFallback or
                    SetRecordingMode or Transport or Seek or RefreshNativeLibraryCatalog or SaveNativeTrackDetails),
                (dispatcher, destination) => dispatcher.SendAsync(command, context with { Request = destination }, cancellationToken), cancellationToken)
            : primary.SendAsync(command, context, cancellationToken);
    }

    /// <inheritdoc />
    public Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> query, RequestContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query is GetDirectNativeMetadataConflicts or ReviewDirectNativeMetadataResolution or GetDirectNativeAppRecordConflicts or GetDirectNativeRatingConflicts)
            return primary.QueryAsync(query, context, cancellationToken);
        return context.DirectCatalog is { } target
            ? RouteAsync(target, context, query.GetType(), false, (dispatcher, destination) => dispatcher.QueryAsync(query, destination, cancellationToken), cancellationToken)
            : primary.QueryAsync(query, context, cancellationToken);
    }

    /// <summary>Validates authority before resolving a shared route or allocating a local per-agreement handler.</summary>
    /// <remarks>2026-11-30: Fail closed for a wrong binding and a revoked write for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query refreshes the selected Direct catalog projection for a new stock result.</remarks>
    /// <remarks>2026-12-15: FR-LIBRARYREPLICA-001#ac-local-review and FR-LIBRARY-002#ac-batch-revert resolve the enrolled private batch before a cold stock read.</remarks>
    private async Task<Outcome<TResult>> RouteAsync<TResult>(DirectPeerCatalogTarget target, RequestContext context, Type request, bool writable,
        Func<RequestDispatcher, RequestContext, Task<Outcome<TResult>>> dispatch, CancellationToken token)
    {
        if (context.OriginInstanceId != origin || origin == Guid.Empty || context.CorrelationId == Guid.Empty)
            return new Outcome<TResult>.Invalid([new("direct-peer-catalog-origin-invalid")]);
        if (native is not null)
        {
            var selectedNative = await store.ReadDirectNativeCatalogAsync(target, writable, token).ConfigureAwait(false);
            if (selectedNative is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var binding })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedDirectNativeCatalog?, TResult>(selectedNative);
            if (binding is not null)
            {
                var scoped = context with { OriginInstanceId = binding.LocalInstanceId };
                if (UsesPlayer(request) && primary.HasRoute(request))
                {
                    _ = native.RoutesFor(target, binding);
                    return await dispatch(primary, scoped).ConfigureAwait(false);
                }
                if (request == typeof(GetFavorite) || request == typeof(SetFavorite) ||
                    request == typeof(GetListeningHistory) || request == typeof(RecordPlay))
                    return await dispatch(native.RoutesFor(target, binding).Dispatcher, scoped).ConfigureAwait(false);
                if (request == typeof(GetActiveNativeManagementOwner) || request == typeof(InspectNativeLibrary) ||
                    request == typeof(RetryNativeLibraryInspection) || request == typeof(RefreshNativeLibraryCatalog))
                    return await dispatch(native.RoutesFor(target, binding).Dispatcher, scoped).ConfigureAwait(false);
                if (request == typeof(GetLibraryBatchMode) || request == typeof(GetLibraryBatchReview) || request == typeof(RevertLibraryBatch))
                    return await dispatch(native.RoutesFor(target, binding).Dispatcher, scoped).ConfigureAwait(false);
                var view = await native.OpenAsync(target, binding, request == typeof(OpenMusicGrid) || request == typeof(BrowseCatalog) || request == typeof(ReadNativeAlbumQueue) ||
                    request == typeof(OpenNativeMusicGrid), token)
                    .ConfigureAwait(false);
                if (view is not Outcome<DirectNativeCatalogViews.CatalogView>.Success { Value: var opened })
                    return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectNativeCatalogViews.CatalogView, TResult>(view);
                return opened.Dispatcher.HasRoute(request) ? await dispatch(opened.Dispatcher, scoped).ConfigureAwait(false) :
                    new Outcome<TResult>.Invalid([new("direct-peer-native-request-unavailable")]);
            }
        }
        var admitted = await store.CheckDirectCatalogAsync(target, writable, token).ConfigureAwait(false);
        if (admitted is Outcome<bool>.Invalid invalid)
            return new Outcome<TResult>.Invalid(invalid.Issues);
        if (admitted is Outcome<bool>.Cancelled)
            return new Outcome<TResult>.Cancelled();
        if (admitted is Outcome<bool>.DependencyFailure failure)
            return new Outcome<TResult>.DependencyFailure(failure.Code, failure.Retryable);
        if (admitted is not Outcome<bool>.Success { Value: true })
            return new Outcome<TResult>.Invalid([new("direct-peer-catalog-unavailable")]);

        var selected = UsesPlayer(request) ? primary : shared.GetOrAdd(target, CreateRoutes).Dispatcher;
        return selected.HasRoute(request) ? await dispatch(selected, context).ConfigureAwait(false) :
            new Outcome<TResult>.Invalid([new("direct-peer-catalog-request-unavailable")]);
    }

    private static bool UsesPlayer(Type request) => request == typeof(LoadPlaylistQueue) || request == typeof(EditQueue) ||
        request == typeof(EnqueueTracks) || request == typeof(SetQueueAutoSave) || request == typeof(PlayQueueEntry) ||
        request == typeof(SetQueueOccurrenceCheck) || request == typeof(ReturnToManualQueue) || request == typeof(LoadNativeAlbumQueue) ||
        request == typeof(Transport) || request == typeof(Seek) || request == typeof(PlayRecordingVersion) ||
        request == typeof(DecideRecordingFallback) || request == typeof(SetRecordingMode);

    /// <summary>Returns the queue publication owner for the selected binding.</summary>
    /// <remarks>2026-11-30: Reuse one batch and playlist owner per agreement for FR-PLAYER-001#ac-queue-autosave.</remarks>
    internal QueuePlaylistPublication QueueFor(DirectPeerCatalogTarget target) => native?.KnownQueue(target) ?? shared.GetOrAdd(target, CreateRoutes).Queue;

    /// <summary>Resolves a saved queue scope before the player restores its publication and batch state.</summary>
    internal async Task PrimeNativeQueueAsync(Guid session, CancellationToken token)
    {
        if (native is null) return;
        var saved = await store.ReadCheckpointAsync(session, token).ConfigureAwait(false);
        if (saved is not Outcome<PlaybackCheckpoint?>.Success { Value: { } checkpoint } ||
            (checkpoint.NativeAlbum?.DirectCatalog ?? checkpoint.PlaylistBacking?.DirectCatalog) is not { } target) return;
        var verified = await store.ReadDirectNativeCatalogAsync(target, false, token).ConfigureAwait(false);
        if (verified is Outcome<SelectedDirectNativeCatalog?>.Success { Value: { } owner }) _ = native.RoutesFor(target, owner);
    }

    /// <summary>Replays interrupted named saves through the verified shared playlist owners.</summary>
    /// <remarks>2026-11-30: Reuse the original intent and receipt at startup for FR-RECORDS-001#ac-offline.</remarks>
    internal async Task ReplayPendingPlaylistSavesAsync(Guid session, RequestContext request, Func<RequestContext, Task> replayQueue, CancellationToken token)
    {
        var pending = await store.FindDirectPlaylistRecoveryAsync(origin, session, token).ConfigureAwait(false);
        if (pending is Outcome<ImmutableArray<DirectPeerCatalogTarget>>.Success { Value: var targets })
        {
            foreach (var target in targets)
            {
                var scoped = request with { DirectCatalog = target };
                await shared.GetOrAdd(target, CreateRoutes).Playlists.ReplayPendingSavesAsync(scoped, token).ConfigureAwait(false);
                await replayQueue(scoped).ConfigureAwait(false);
            }
        }
        if (native is null) return;
        var nativePending = await store.FindNativeDirectPlaylistRecoveryAsync(session, token).ConfigureAwait(false);
        if (nativePending is not Outcome<ImmutableArray<(DirectPeerCatalogTarget Target, SelectedDirectNativeCatalog Owner)>>.Success { Value: var nativeTargets })
            return;
        foreach (var (target, owner) in nativeTargets)
        {
            var scoped = request with { DirectCatalog = target, OriginInstanceId = owner.LocalInstanceId };
            await native.RoutesFor(target, owner).Playlists.ReplayPendingSavesAsync(scoped, token).ConfigureAwait(false);
            await replayQueue(scoped).ConfigureAwait(false);
        }
    }

    /// <summary>Composes existing rating, batch and listener handlers with this agreement's local write owner.</summary>
    /// <remarks>2026-11-30: Persist private stages under the agreement for FR-LIBRARY-002#ac-batch-local.</remarks>
    private SelectedRoutes CreateRoutes(DirectPeerCatalogTarget target)
    {
        var scope = new LibraryBatchScope(target.AgreementId, origin) { IsDirectPeer = true };
        var ratings = new DirectCatalogRatings(store, target);
        var batch = new LibraryBatchHandlers(scope, store, ratings);
        var routes = new RequestDispatcher.Builder();
        var browse = new DirectCatalogBrowse(store, target, scope, media);
        routes.RegisterQuery<BrowseCatalog, CatalogPage>(browse)
            .RegisterQuery<OpenMusicGrid, MusicGridResult>(browse)
            .RegisterQuery<ReadMusicGridRange, MusicGridRange>(browse)
            .RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(browse)
            .RegisterQuery<GetTrackAvailability, TrackAvailabilitySnapshot>(browse);
        new DirectPeerTagHandlers(target.LocalCatalogId, new DirectCatalogTags(store, target, scope), batch).Register(routes);
        new DirectPeerRemovalHandlers(new DirectCatalogRemoval(store, target, scope), batch).Register(routes);
        batch.Register(routes);
        new TrackRatingHandlers(scope, ratings, ratings, batch).Register(routes);
        new LibraryListenerHandlers(new(target.AgreementId, origin), new DirectCatalogListening(store, target), batch).RegisterListenerCommands(routes);
        var storage = new DirectCatalogPlaylists(store, target, origin);
        var playlists = new PlaylistWorkspaceHandlers(storage, storage, storage, storage, origin, batch);
        playlists.Register(routes);
        var dispatcher = routes.Build(typeof(BrowseCatalog), typeof(OpenMusicGrid), typeof(ReadMusicGridRange), typeof(ResolveMusicGridSelection),
            typeof(GetTrackAvailability), typeof(GetTrackTags), typeof(EditTrackTags), typeof(GetLibraryJob),
            typeof(GetTrackRating), typeof(SetTrackRating), typeof(GetLibraryBatchReview),
            typeof(GetRemovalPlan), typeof(RemoveTracks),
            typeof(CommitLibraryBatch), typeof(RevertLibraryBatch), typeof(GetFavorite), typeof(SetFavorite),
            typeof(GetListeningHistory), typeof(RecordPlay), typeof(GetPublishedPlaylist), typeof(SavePlaylist));
        return new(dispatcher, playlists, new(storage, storage, storage, origin, batch, target));
    }

    private sealed record SelectedRoutes(RequestDispatcher Dispatcher, PlaylistWorkspaceHandlers Playlists, QueuePlaylistPublication Queue);
}
