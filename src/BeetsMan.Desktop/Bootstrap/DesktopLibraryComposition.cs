using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.MetadataProviders;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Supplies the already registered library endpoint and the caller-owned authenticated dependencies.</summary>
/// <remarks>2026-11-25: Bind FR-RECORDS-001#ac-replicate and FR-LIBRARY-002#ac-batch-commit to the configured host. The private import stage belongs outside media shares.</remarks>
public sealed record DesktopHostBinding(Uri Endpoint, HttpClient Client, IRegisteredHostTokenProvider Credentials,
    IImportSourcePicker? ImportPicker = null, ILibraryBatchImportFiles? PrivateImports = null);

public sealed partial class DesktopStartup
{
    /// <summary>Registers the local library state and binds every implemented library mutation to one batch owner.</summary>
    /// <remarks>2026-11-25: Compose FR-LIBRARY-002#ac-batch-local, ac-batch-review, ac-batch-commit and ac-batch-revert, FR-PLAYER-001#ac-queue-autosave and FR-RECORDS-001#ac-replicate.</remarks>
    /// <remarks>2026-11-26: Compose SCR36 copy observations and a private stage for FR-BEETS-001#ac-import and FR-LIBRARY-002#ac-batch-local.</remarks>
    /// <remarks>2026-11-27: Register local and host-backed track ratings for FR-LIBRARY-003#ac-track-rating and ac-rating-batch.</remarks>
    /// <remarks>2026-11-30: Compose authoritative standalone playlists and private favorite batches for FR-PEERSYNC-001#ac-committed-records.</remarks>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-full-replica routes playlists and listener records to the verified local Registered native owner.</remarks>
    private (QueuePlaylistPublication Queue, PlaybackPreferenceHandlers Preferences, PlaylistWorkspaceHandlers Playlists,
        LibraryBatchHandlers Batches, IMetadataLookup Metadata) RegisterLibrary(RequestDispatcher.Builder routes,
        LiteDbDesktopPlaylistStore store, LiteDbCatalogReader catalog, LibraryBatchScope scope, BootstrapSettings settings, INativeLibraryWorker nativeWorker,
        Func<ImportCopyProgress, Task> importProgress, Func<CancellationToken, Task<Outcome<NativeLibraryActivation>>> activateRegisteredNative,
        ILogger metadataLog)
    {
        var offline = new UnconfiguredLibraryHost();
        IPlaylistPublicationHost playlistHost = new StandalonePlaylistPublication(store, scope);
        IApprovedLibraryBatchPublisher batchHost = new StandaloneLibraryBatchPublisher(store);
        ILibraryRecordHost recordHost = offline;
        ICatalogReplicaHost replicaHost = offline;
        var privateImports = host?.PrivateImports ?? (host?.ImportPicker is not null ? FindPrivateImportStage(settings) : null);
        if (host is { } connected)
        {
            playlistHost = new HttpPlaylistPublicationHost(connected.Client, connected.Endpoint, library, connected.Credentials);
            batchHost = new HttpApprovedLibraryBatchPublisher(connected.Client, connected.Endpoint, library, connected.Credentials, privateImports);
            recordHost = new HttpLibraryRecordHost(connected.Client, connected.Endpoint, library, origin, connected.Credentials);
            replicaHost = new HttpCatalogReplicaHost(connected.Client, connected.Endpoint, library, origin, connected.Credentials);
        }

        var audioRemoval = new NativeLocalAudioFileOwner();
        var removalFiles = new NativeRemovalBatchFiles(store, nativeWorker, audioRemoval);
        var batches = new LibraryBatchHandlers(scope, store, batchHost, privateImports,
            new NativeLocalBatchPublisher(store, nativeWorker, batchHost, removalFiles));
        batches.Register(routes);
        var nativeTags = new RegisteredNativeTrackCommands(store, catalog, nativeWorker, scope, batches, audioRemoval);
        var ratingTransport = host is { } ratingHost
            ? new HttpTrackRatingWriter(ratingHost.Client, ratingHost.Endpoint, library, ratingHost.Credentials)
            : null;
        new TrackRatingHandlers(scope, store, (ITrackRatingWriter?)ratingTransport ?? store, batches, ratingTransport,
            new SelectedNativeTrackRatings(store, catalog, scope)).Register(routes);
        var playlistOwner = new RegisteredNativeCatalogPlaylists(store, library, origin, playlistHost, catalog,
            selection => catalog.UsesNativeSelection(selection.LocalCatalogId, selection.AgreementId, selection.SnapshotId));
        var playlists = new PlaylistWorkspaceHandlers(playlistOwner, playlistOwner, playlistOwner, playlistOwner, origin, batches);
        playlists.Register(routes);
        var listenerStore = new RegisteredNativeListenerRecords(store, catalog);
        var listener = new LibraryRecordHandlers(new(library, origin), store, recordHost, batches, listenerStore,
            () => host is null || catalog.HasRegisteredNativeSelection);
        var registeredNativeEdits = RegisterRegisteredNativeEdits(routes, store, catalog, nativeWorker);
        new CatalogReplicaHandlers(library, origin, replicaHost, store, listener, registeredNativeEdits).Register(routes);
        new RegisteredNativeMetadataConflictHandlers(library, origin, registeredNativeEdits).Register(routes);
        new RegisteredNativeMetadataSettlementHandlers(library, origin, registeredNativeEdits).Register(routes);
        new RegisteredNativeFavoriteConflictHandlers(library, origin, registeredNativeEdits).Register(routes);
        new RegisteredNativeRatingConflictHandlers(library, origin, registeredNativeEdits).Register(routes);
        // 2026-11-25: Register scoped enrollment and revocation for FR-RECORDS-001#ac-register.
        new DesktopRegistrationHandlers(library, origin, host is { } binding
            ? new HttpDesktopRegistrationHost(binding.Client, binding.Endpoint, library, origin, binding.Credentials) : null).Register(routes);
        new RegisteredNativeReplicaEnrollmentHandlers(library, origin, host is { } enrollmentHost
            ? new HttpRegisteredNativeReplicaEnrollmentHost(enrollmentHost.Client, enrollmentHost.Endpoint, library, origin,
                enrollmentHost.Credentials) : null, store).Register(routes);
        RegisterRegisteredNativeBaseline(routes, store, settings, activateRegisteredNative);
        RegisterNativeRecoverySnapshots(routes, settings);
        // 2026-11-25: Bind native library setup and provisioned settings for FR-BEETS-001#ac-open.
        new HostLibrarySetupHandlers(library, origin, host is { } setup
            ? new HttpBeetsLibrarySetup(setup.Client, setup.Endpoint, library, origin, setup.Credentials) : null).Register(routes);
        if (host is { } registered)
        {
            var intake = new HttpImportIntakeHost(registered.Client, registered.Endpoint, library, registered.Credentials, importProgress);
            new ImportIntakeHandlers(library, registered.ImportPicker, intake, batches, catalog, nativeTags).Register(routes);
            var maintenance = new HttpLibraryMaintenanceHost(registered.Client, registered.Endpoint, library, registered.Credentials);
            new LibraryMaintenanceHandlers(scope, maintenance, batches, nativeTags).Register(routes);
        }
        else
            nativeTags.RegisterLocalOnly(routes);

        var providers = new MetadataProviderCatalog(
            [new MusicBrainzMetadataProvider(MusicBrainzMetadataProvider.DefaultClient, new Uri("https://musicbrainz.org"),
                TimeProvider.System, metadataLog), .. configuredMetadataProviders]);
        var preferences = new PlaybackPreferenceHandlers(library, store, host is null ? null : recordHost, providers.CanSelect);
        preferences.Register(routes);
        var metadata = new MetadataProviderHandlers(origin, preferences, providers, new EmbeddedMetadataReader(metadataLog));
        metadata.Register(routes);
        return (new QueuePlaylistPublication(playlistOwner, playlistOwner, playlistOwner, origin, batches), preferences, playlists, batches, metadata);
    }

    /// <summary>Locates a stable import stage outside both the media tree and configured shares.</summary>
    /// <remarks>2026-11-26: Keep private audio copies isolated for FR-LIBRARY-002#ac-batch-local.</remarks>
    /// <remarks>2026-12-15: FR-LIBRARY-002#ac-batch-revert keeps Direct agreement and catalog copies separate from ordinary copies with the same operation.</remarks>
    private ILibraryBatchImportFiles? FindPrivateImportStage(BootstrapSettings settings, DirectPeerCatalogTarget? direct = null)
    {
        foreach (var candidate in new[] { settings.DatabasePath + ".import-stage", settings.SettingsPath + ".import-stage" })
        {
            try
            {
                var path = DesktopBootstrapEnvironment.ResolvePhysicalPath(candidate);
                if (direct is { } target)
                    path = Path.Combine(path, "direct", target.AgreementId.ToString("N"), target.LocalCatalogId.ToString("N"));
                if (storageEnvironment.IsPrivateTree(path))
                    return new FileLibraryBatchImportStage(path, DesktopBootstrapEnvironment.ResolvePhysicalPath(settings.MusicRoot));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // The setup snapshots remain usable when neither location can safely stage local copies.
            }
        }
        return null;
    }

    /// <summary>Allows local reads and staging before an authenticated host transport is configured.</summary>
    private sealed class UnconfiguredLibraryHost : ILibraryRecordHost, ICatalogReplicaHost
    {
        public Task<Outcome<LibraryRecordReceipt>> PublishAsync(LibraryRecordIntent change, Guid operation, CancellationToken token) =>
            Unavailable<LibraryRecordReceipt>();

        public Task<Outcome<CatalogFeedPage>> ReadChangesAsync(long after, long? upper, CancellationToken token) => Unavailable<CatalogFeedPage>();

        public Task<Outcome<CatalogAcknowledgementReceipt>> AcknowledgeAsync(long through, CancellationToken token) => Unavailable<CatalogAcknowledgementReceipt>();

        public Task<Outcome<CatalogSnapshotPage>> BeginSnapshotAsync(Guid snapshotId, long expectedCursor, CancellationToken token) =>
            Unavailable<CatalogSnapshotPage>();

        public Task<Outcome<CatalogSnapshotPage>> ReadSnapshotAsync(Guid snapshotId, int offset, CancellationToken token) => Unavailable<CatalogSnapshotPage>();

        private static Task<Outcome<T>> Unavailable<T>() => Task.FromResult<Outcome<T>>(new Outcome<T>.DependencyFailure("library-host-unconfigured", true));
    }
}
