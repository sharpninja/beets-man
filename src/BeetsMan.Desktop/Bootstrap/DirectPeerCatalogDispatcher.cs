using System.Collections.Concurrent;
using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Dispatches ordinary library requests to the explicitly selected, verified direct catalog.</summary>
/// <remarks>2026-11-30: Keep the personal catalog separate from shared normal commands for FR-PEERSYNC-001#ac-committed-records.</remarks>
/// <remarks>2026-11-30: Select the shared Library browse and availability handlers for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal sealed class DirectPeerCatalogDispatcher(RequestDispatcher primary, LiteDbDesktopPlaylistStore store, Guid origin, string musicRoot) : IRequestDispatcher
{
    private readonly ConcurrentDictionary<DirectPeerCatalogTarget, SelectedRoutes> shared = new();
    private readonly LocalCatalogMedia media = new(musicRoot);

    /// <inheritdoc />
    public Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> command, CommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return context.Request.DirectCatalog is { } target
            ? RouteAsync(target, context.Request, command.GetType(), command.GetType() != typeof(RevertLibraryBatch) &&
                command is not (LoadPlaylistQueue or PlayQueueEntry or Transport or Seek),
                dispatcher => dispatcher.SendAsync(command, context, cancellationToken), cancellationToken)
            : primary.SendAsync(command, context, cancellationToken);
    }

    /// <inheritdoc />
    public Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> query, RequestContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return context.DirectCatalog is { } target
            ? RouteAsync(target, context, query.GetType(), false, dispatcher => dispatcher.QueryAsync(query, context, cancellationToken), cancellationToken)
            : primary.QueryAsync(query, context, cancellationToken);
    }

    /// <summary>Validates authority before resolving a shared route or allocating a local per-agreement handler.</summary>
    /// <remarks>2026-11-30: Fail closed for a wrong binding and a revoked write for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    private async Task<Outcome<TResult>> RouteAsync<TResult>(DirectPeerCatalogTarget target, RequestContext context, Type request, bool writable,
        Func<RequestDispatcher, Task<Outcome<TResult>>> dispatch, CancellationToken token)
    {
        if (context.OriginInstanceId != origin || origin == Guid.Empty || context.CorrelationId == Guid.Empty)
            return new Outcome<TResult>.Invalid([new("direct-peer-catalog-origin-invalid")]);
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
        return selected.HasRoute(request) ? await dispatch(selected).ConfigureAwait(false) :
            new Outcome<TResult>.Invalid([new("direct-peer-catalog-request-unavailable")]);
    }

    private static bool UsesPlayer(Type request) => request == typeof(LoadPlaylistQueue) || request == typeof(EditQueue) ||
        request == typeof(EnqueueTracks) || request == typeof(SetQueueAutoSave) || request == typeof(PlayQueueEntry) ||
        request == typeof(Transport) || request == typeof(Seek);

    /// <summary>Returns the queue publication owner for the selected binding.</summary>
    /// <remarks>2026-11-30: Reuse one batch and playlist owner per agreement for FR-PLAYER-001#ac-queue-autosave.</remarks>
    internal QueuePlaylistPublication QueueFor(DirectPeerCatalogTarget target) => shared.GetOrAdd(target, CreateRoutes).Queue;

    /// <summary>Replays interrupted named saves through the verified shared playlist owners.</summary>
    /// <remarks>2026-11-30: Reuse the original intent and receipt at startup for FR-RECORDS-001#ac-offline.</remarks>
    internal async Task ReplayPendingPlaylistSavesAsync(Guid session, RequestContext request, Func<RequestContext, Task> replayQueue, CancellationToken token)
    {
        var pending = await store.FindDirectPlaylistRecoveryAsync(origin, session, token).ConfigureAwait(false);
        if (pending is not Outcome<ImmutableArray<DirectPeerCatalogTarget>>.Success { Value: var targets })
            return;
        foreach (var target in targets)
        {
            var scoped = request with { DirectCatalog = target };
            await shared.GetOrAdd(target, CreateRoutes).Playlists.ReplayPendingSavesAsync(scoped, token).ConfigureAwait(false);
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
