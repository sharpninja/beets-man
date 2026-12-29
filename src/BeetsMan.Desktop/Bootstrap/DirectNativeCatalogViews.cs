using System.Collections.Concurrent;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Opens normal Library reads on the selected local native catalog and maintains its virtualized grid index.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-full-replica keeps a published native catalog readable while individual files are still pending.</remarks>
/// <remarks>2026-12-15: TR-NATIVELIBRARY-ARCH-001#ac-contract separates locally admitted batch operations from the refreshable stock projection.</remarks>
internal sealed class DirectNativeCatalogViews(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker,
    NativeIntakeComposition? intake = null,
    Func<DirectPeerCatalogTarget, string, ILibraryBatchImportFiles?>? openPrivateImports = null,
    Action<RequestDispatcher.Builder, LiteDbCatalogReader, Func<IRequestDispatcher>>? registerTrackDetails = null)
{
    private readonly ConcurrentDictionary<DirectPeerCatalogTarget, CatalogView> views = new();
    private readonly NativeWorkspaceCatalog native = new(store, worker);

    internal async Task<Outcome<CatalogView>> OpenAsync(DirectPeerCatalogTarget target, SelectedDirectNativeCatalog selected,
        bool refresh, CancellationToken token)
    {
        var view = RoutesFor(target, selected);
        try { await view.Gate.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new Outcome<CatalogView>.Cancelled(); }
        try
        {
            if (!refresh && view.Selection == selected)
                return new Outcome<CatalogView>.Success(view);
            var read = await native.ReadAsync(selected.Binding, token, allowNewMappings: false).ConfigureAwait(false);
            if (read is not Outcome<NativeWorkspaceRows>.Success { Value: var rows })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeWorkspaceRows, CatalogView>(read);
            var verified = await store.ReadDirectNativeCatalogAsync(target, false, token).ConfigureAwait(false);
            if (verified is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var current })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedDirectNativeCatalog?, CatalogView>(verified);
            if (current is null || current.Binding != selected.Binding || current.SnapshotId != selected.SnapshotId)
                return new Outcome<CatalogView>.Conflict("native-replica-catalog-binding-changed", null);
            view.Reader.ActivateNativeCatalog(rows, target.AgreementId, selected.SnapshotId, selected.IsSource
                ? (track, path) => store.ReadNativeImportGenerationAvailability(current.Binding, track, path, verifyContent: false) ?? rows.Media.Resolve(path)
                : (track, path) => store.ReadDirectNativeMediaAvailability(target, track, path));
            view.Selection = current;
            return new Outcome<CatalogView>.Success(view);
        }
        finally { view.Gate.Release(); }
    }

    internal CatalogView RoutesFor(DirectPeerCatalogTarget target, SelectedDirectNativeCatalog selected) =>
        views.AddOrUpdate(target, _ => CreateView(target, selected),
            (_, view) => view.Matches(selected) ? view : CreateView(target, selected));

    /// <summary>Composes routes for the verified Direct agreement and its selected local native catalog.</summary>
    /// <remarks>2026-12-15: FR-LIBRARYREPLICA-001#ac-local-review and FR-LIBRARY-002#ac-batch-revert use the exact enrolled owner and private copy location.</remarks>
    private CatalogView CreateView(DirectPeerCatalogTarget target, SelectedDirectNativeCatalog selected) =>
        new(store, worker, native, selected, new(selected.Binding.LibraryId, selected.LocalInstanceId)
        {
            IsDirectPeer = true,
            NativeDirectCatalog = target
        }, intake, openPrivateImports?.Invoke(target, selected.Binding.MusicRoot),
            (expected, token) => RefreshSelectedAsync(target, expected, token), registerTrackDetails);

    /// <summary>Reopens exactly the active Direct local binding and reports its verified native counts.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write refreshes the chosen local copy without transport or native writes.</remarks>
    private async Task<Outcome<NativeLibraryActivation>> RefreshSelectedAsync(DirectPeerCatalogTarget target, NativeCatalogScope expected,
        CancellationToken token)
    {
        var selected = await store.ReadDirectNativeCatalogAsync(target, writable: false, token).ConfigureAwait(false);
        if (selected is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var current })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedDirectNativeCatalog?, NativeLibraryActivation>(selected);
        if (current is null || !NativeCatalogActivation.MatchesOwner(expected, current.Binding))
            return new Outcome<NativeLibraryActivation>.Conflict("native-library-binding-changed", current?.Binding.Revision);
        var opened = await OpenAsync(target, current, refresh: true, token).ConfigureAwait(false);
        if (opened is not Outcome<CatalogView>.Success { Value: var view })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<CatalogView, NativeLibraryActivation>(opened);
        return view.Reader.ReadActiveManagementActivation(current.Binding);
    }

    internal QueuePlaylistPublication? KnownQueue(DirectPeerCatalogTarget target) => views.TryGetValue(target, out var view) ? view.Queue : null;

    /// <summary>Gets a locally cached conflict label without materializing a catalog or changing the reviewed approval.</summary>
    internal string? ReadNativeConflictTrackTitle(DirectNativeRatingConflictToken reviewed) =>
        views.TryGetValue(new(reviewed.Scope.AgreementId, reviewed.LocalCatalogId), out var view)
            ? view.Reader.ReadNativeConflictTrackTitle(reviewed) : null;

    internal sealed class CatalogView
    {
        /// <summary>Registers the selected catalog operations, including batch control independent of a loaded stock projection.</summary>
        /// <remarks>2026-12-15: TR-NATIVELIBRARY-ARCH-001#ac-contract and TEST-NATIVELIBRARY-001#ac-mock-then-bind bind the cold recovery test through these production routes.</remarks>
        internal CatalogView(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker, NativeWorkspaceCatalog native,
            SelectedDirectNativeCatalog selected, LibraryBatchScope scope, NativeIntakeComposition? intake,
            ILibraryBatchImportFiles? privateImports,
            Func<NativeCatalogScope, CancellationToken, Task<Outcome<NativeLibraryActivation>>> refresh,
            Action<RequestDispatcher.Builder, LiteDbCatalogReader, Func<IRequestDispatcher>>? registerTrackDetails)
        {
            Binding = selected.Binding;
            Snapshot = selected.SnapshotId;
            var binding = selected.Binding;
            Reader = new(store, binding.LibraryId, binding.MusicRoot, () => Selection is { IsActive: false }, batchScope: scope);
            var audio = new NativeLocalAudioFileOwner();
            var removalFiles = new NativeRemovalBatchFiles(store, worker, audio);
            var nativePublisher = new NativeLocalBatchPublisher(store, worker, new StandaloneLibraryBatchPublisher(store), removalFiles);
            var batches = new LibraryBatchHandlers(scope, store,
                new DirectNativePlaylistBatchPublisher(store, worker, nativePublisher, removalFiles), privateImports);
            var playlists = new DirectNativeCatalogPlaylists(store, scope);
            Playlists = new(playlists, playlists, playlists, playlists, scope.OriginInstanceId, batches);
            Queue = new(playlists, playlists, playlists, scope.OriginInstanceId, batches, scope.NativeDirectCatalog);
            var tags = new NativeReplicaTrackTags(store, worker, native, binding, scope, scope.NativeDirectCatalog!.Value.AgreementId, binding.LocalCatalogId);
            var removal = new NativeReplicaRemovalHandlers(scope, binding.LocalCatalogId, new NativeReplicaRemoval(store, worker, native, Reader,
                scope, binding, scope.NativeDirectCatalog.Value.AgreementId, selected.SnapshotId, audio), batches);
            var tagHandlers = new NativeReplicaTagHandlers(binding.LibraryId, scope.NativeDirectCatalog.Value.AgreementId, binding.LocalCatalogId,
                scope.OriginInstanceId, tags, batches);
            var builder = new RequestDispatcher.Builder()
                .RegisterQuery<BrowseCatalog, CatalogPage>(Reader)
                .RegisterQuery<ReadNativeAlbumQueue, NativeAlbumQueueSource>(Reader)
                .RegisterQuery<OpenMusicGrid, MusicGridResult>(Reader)
                .RegisterQuery<ReadMusicGridRange, MusicGridRange>(Reader)
                .RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(Reader)
                .RegisterQuery<GetTrackAvailability, TrackAvailabilitySnapshot>(Reader)
                .RegisterQuery<GetActiveNativeManagementOwner, NativeCatalogScope?>(new NativeManagementOwnerQuery(Reader))
                .RegisterCommand<RefreshNativeLibraryCatalog, NativeLibraryActivation>(new ScopedRefresh(refresh));
            // 2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and ac-inspection bind the exact selected Direct native owner.
            new NativeLibraryReadHandlers(worker, Reader, Reader, media: Reader).Register(builder);
            intake?.Register(builder, store, worker, Reader, batches);
            batches.Register(builder);
            Playlists.Register(builder);
            tagHandlers.Register(builder, includeJob: false);
            removal.Register(builder);
            builder.RegisterQuery<GetLibraryJob, LibraryJobStatus>(new NativeCatalogJobs(removal, tagHandlers));
            new TrackRatingHandlers(scope, store, store, batches, native: new SelectedNativeTrackRatings(store, Reader, scope)).Register(builder);
            new LibraryListenerHandlers(new(scope.LibraryId, scope.OriginInstanceId), new DirectNativeCatalogListening(store, scope), batches)
                .RegisterListenerCommands(builder);
            // 2026-12-27: Nested tag commands stay on this admitted catalog dispatcher for FR-PLAYBACKPROFILE-001#ac-track-details.
            RequestDispatcher scopedDispatcher = null!;
            registerTrackDetails?.Invoke(builder, Reader, () => scopedDispatcher);
            Dispatcher = scopedDispatcher = builder.Build(typeof(GetActiveNativeManagementOwner), typeof(OpenNativeMusicGrid), typeof(InspectNativeLibrary), typeof(RetryNativeLibraryInspection),
                typeof(RefreshNativeLibraryCatalog),
                typeof(EditTrackTags), typeof(GetTrackTags), typeof(GetTrackRating), typeof(SetTrackRating),
                typeof(GetRemovalPlan), typeof(RemoveTracks), typeof(GetLibraryJob),
                typeof(GetLibraryBatchMode), typeof(GetLibraryBatchReview), typeof(RevertLibraryBatch),
                typeof(CommitLibraryBatch), typeof(GetPublishedPlaylist), typeof(SavePlaylist));
        }

        private NativeLibraryBinding Binding { get; }
        private Guid Snapshot { get; }
        internal bool Matches(SelectedDirectNativeCatalog selected) => Binding == selected.Binding && Snapshot == selected.SnapshotId;
        internal SemaphoreSlim Gate { get; } = new(1);
        internal LiteDbCatalogReader Reader { get; }
        internal RequestDispatcher Dispatcher { get; }
        internal PlaylistWorkspaceHandlers Playlists { get; }
        internal QueuePlaylistPublication Queue { get; }
        internal SelectedDirectNativeCatalog? Selection { get; set; }
    }

    /// <summary>Exposes explicit refresh only for the already selected Direct view.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write checks the expected native copy before invoking its read owner.</remarks>
    private sealed class ScopedRefresh(Func<NativeCatalogScope, CancellationToken, Task<Outcome<NativeLibraryActivation>>> refresh)
        : ICommandHandler<RefreshNativeLibraryCatalog, NativeLibraryActivation>
    {
        /// <inheritdoc />
        public Task<Outcome<NativeLibraryActivation>> HandleAsync(RefreshNativeLibraryCatalog command, CommandContext context,
            CancellationToken token) => command is { ExpectedOwner: { } scope, ConfigurationFingerprint: null }
                ? refresh(scope, token)
                : Task.FromResult<Outcome<NativeLibraryActivation>>(new Outcome<NativeLibraryActivation>.Invalid([new("native-refresh-owner-required")]));
    }

    private sealed class NativeCatalogJobs(NativeReplicaRemovalHandlers removal, NativeReplicaTagHandlers tags)
        : IQueryHandler<GetLibraryJob, LibraryJobStatus>
    {
        public async Task<Outcome<LibraryJobStatus>> HandleAsync(GetLibraryJob query, RequestContext context, CancellationToken token)
        {
            var job = await removal.ReadJobAsync(query, context, token).ConfigureAwait(false);
            return job is Outcome<LibraryJobStatus>.Invalid { Issues: [{ Code: "library-job-not-found" }] }
                ? await tags.HandleAsync(query, context, token).ConfigureAwait(false) : job;
        }
    }
}
