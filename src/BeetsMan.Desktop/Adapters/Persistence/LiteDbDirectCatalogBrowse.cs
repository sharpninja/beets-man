using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Captures the complete fence for a page of shared catalog records.</summary>
/// <remarks>2026-11-30: Bind cursor scope, journal revision and batch revision for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
internal sealed record DirectCatalogBrowseState(Guid CatalogId, Guid AgreementId, Guid SnapshotId, long Revision, LocalMaintenanceCatalog Local, bool Offline);

/// <summary>Exposes Library filters and playback availability against one selected agreement.</summary>
/// <remarks>2026-11-30: Use the normal Library CQRS contract for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal sealed class DirectCatalogBrowse(LiteDbDesktopPlaylistStore store, DirectPeerCatalogTarget target, LibraryBatchScope batchScope, LocalCatalogMedia media) :
    IQueryHandler<BrowseCatalog, CatalogPage>, IQueryHandler<GetTrackAvailability, TrackAvailabilitySnapshot>,
    IQueryHandler<OpenMusicGrid, MusicGridResult>, IQueryHandler<ReadMusicGridRange, MusicGridRange>,
    IQueryHandler<ResolveMusicGridSelection, MusicGridSelection>
{
    private readonly MusicGridCatalogIndex musicGrid = new();

    /// <inheritdoc />
    public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token) =>
        store.BrowseDirectCatalogAsync(target, batchScope, query, media, token);

    /// <inheritdoc />
    public Task<Outcome<TrackAvailabilitySnapshot>> HandleAsync(GetTrackAvailability query, RequestContext context, CancellationToken token) =>
        store.ReadDirectTrackAvailabilityAsync(target, batchScope, query, media, token);

    /// <inheritdoc />
    public Task<Outcome<MusicGridResult>> HandleAsync(OpenMusicGrid query, RequestContext context, CancellationToken token)
    {
        if (!MusicGridCatalogIndex.IsValid(query))
            return Task.FromResult<Outcome<MusicGridResult>>(new Outcome<MusicGridResult>.Invalid([new("invalid-music-grid-criteria")]));

        var attempt = musicGrid.BeginOpen(query.SurfaceId, context.OriginInstanceId);
        return store.ReadDirectCatalogProjectionAsync<MusicGridResult>(target, batchScope, media,
            projection => LiteDbCatalogReader.OpenSharedGrid(musicGrid, query, context.OriginInstanceId, attempt, projection.State,
                projection.ReadCatalog(), projection.Availability, token), token);
    }

    /// <inheritdoc />
    public Task<Outcome<MusicGridRange>> HandleAsync(ReadMusicGridRange query, RequestContext context, CancellationToken token) =>
        store.ReadDirectCatalogProjectionAsync<MusicGridRange>(target, batchScope, media,
            projection => musicGrid.Read(query, context.OriginInstanceId, LiteDbCatalogReader.SharedGridRevision(projection.State), projection.Availability, token),
            token);

    /// <inheritdoc />
    public Task<Outcome<MusicGridSelection>> HandleAsync(ResolveMusicGridSelection query, RequestContext context, CancellationToken token) =>
        store.ReadDirectCatalogProjectionAsync<MusicGridSelection>(target, batchScope, media,
            projection => musicGrid.Resolve(query, context.OriginInstanceId, LiteDbCatalogReader.SharedGridRevision(projection.State), projection.Availability, token),
            token);
}

/// <summary>Exposes the current shared catalog data while its owning repository lane is held.</summary>
/// <remarks>2026-12-04: Validate shared grid results against the selected agreement and current catalog for TR-MUSICGRID-ARCH-001#ac-contract.</remarks>
internal sealed record DirectCatalogBrowseProjection(DirectCatalogBrowseState State,
    Func<IReadOnlyDictionary<CatalogCategory, Dictionary<Guid, BsonDocument>>> ReadCatalog, MusicGridAvailability Availability);

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reads selected catalog editions and private staged changes in one coherent page.</summary>
    /// <remarks>2026-11-30: Retain the selected catalog while discovery is disabled for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<CatalogPage>> BrowseDirectCatalogAsync(DirectPeerCatalogTarget target, LibraryBatchScope batchScope, BrowseCatalog query,
        LocalCatalogMedia media, CancellationToken token) => ReadDirectCatalogProjectionAsync<CatalogPage>(target, batchScope, media,
        projection => LiteDbCatalogReader.BrowseShared(query, projection.State, projection.ReadCatalog, projection.Availability.Invoke, token), token);

    /// <summary>Reads or fences a shared projection under the selected catalog's store lane.</summary>
    /// <remarks>2026-12-04: Authorize every open, range, and selection and resolve current revisions and media for TR-MUSICGRID-ARCH-001.</remarks>
    internal Task<Outcome<TResult>> ReadDirectCatalogProjectionAsync<TResult>(DirectPeerCatalogTarget target, LibraryBatchScope batchScope,
        LocalCatalogMedia media, Func<DirectCatalogBrowseProjection, Outcome<TResult>> read, CancellationToken token) =>
        InDirectCatalogAsync<TResult>(target, false, (repository, local, progress) =>
    {
        var manifest = progress.Manifest!;
        var consent = repository.Find(target.AgreementId)!;
        var revision = DirectCatalogRevision(repository, local, progress);
        var batch = ReadLocalMaintenanceCatalog(batchScope);
        var discovery = ReadDiscovery(database.GetCollection<BsonDocument>(PreferenceOverrides));
        var offline = !consent.IsActive || !progress.PeerConfirmed || discovery is not Outcome<DirectPeerDiscoveryPreference>.Success { Value.Enabled: true };
        var state = new DirectCatalogBrowseState(target.LocalCatalogId, target.AgreementId, manifest.SnapshotId, revision, batch, offline);
        return read(new(state, () => DirectBrowseDocuments(repository, target, manifest, consent.Transcript.Terms.RecordKinds, batch, token),
            (track, _) => DirectTrackAvailability(repository, local, progress, target, track, media)));
    }, token);

    /// <summary>Reports local availability for the exact visible shared track versions.</summary>
    /// <remarks>2026-11-30: Preserve scope when the primary library has matching IDs for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    internal Task<Outcome<TrackAvailabilitySnapshot>> ReadDirectTrackAvailabilityAsync(DirectPeerCatalogTarget target, LibraryBatchScope batchScope,
        GetTrackAvailability query, LocalCatalogMedia media, CancellationToken token) => InDirectCatalogAsync<TrackAvailabilitySnapshot>(target, false, (repository, local, progress) =>
    {
        var batch = ReadLocalMaintenanceCatalog(batchScope);
        var tracks = ImmutableDictionary.CreateBuilder<Guid, TrackAvailability>();
        foreach (var track in query.TrackIds.IsDefault ? [] : query.TrackIds.Distinct())
        {
            token.ThrowIfCancellationRequested();
            tracks.Add(track, batch.Includes(track) ? DirectTrackAvailability(repository, local, progress, target, track, media) : TrackAvailability.Unknown);
        }
        return new Outcome<TrackAvailabilitySnapshot>.Success(new(DirectCatalogRevision(repository, local, progress), tracks.ToImmutable()));
    }, token);

    private static IReadOnlyDictionary<CatalogCategory, Dictionary<Guid, BsonDocument>> DirectBrowseDocuments(IDirectPeerRecordRepository repository,
        DirectPeerCatalogTarget target, DirectPeerBaselineManifest manifest, DirectPeerRecordKinds kinds, LocalMaintenanceCatalog local, CancellationToken token)
    {
        var offsets = repository.ListBaselineOffsets(manifest);
        var changed = repository.ListModifiedRecords(manifest).ToHashSet();
        var documents = new Dictionary<CatalogCategory, Dictionary<Guid, BsonDocument>>();
        var draftArtists = new Dictionary<Guid, CatalogFeedChange>();
        foreach (var key in offsets.Keys.Union(changed))
        {
            token.ThrowIfCancellationRequested();
            var category = key.Kind switch
            {
                CatalogEntityKind.Artist => CatalogCategory.Artists, CatalogEntityKind.Album => CatalogCategory.Albums,
                CatalogEntityKind.Track => CatalogCategory.Tracks, CatalogEntityKind.Playlist => CatalogCategory.Playlists, _ => (CatalogCategory?)null
            };
            if (category is null)
                continue;
            var selected = changed.Contains(key) ? DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, manifest, key) :
                new DirectPeerSelectedRecord(1, DirectPeerRecordJournal.BaselineRow(repository, manifest, key, offsets, kinds).Change, false) { EditionCount = 1 };
            if (selected.Change is not { Operation: CatalogEntityOperation.Upsert } change)
                continue;
            if (category == CatalogCategory.Tracks && local.Includes(key.RecordId) && local.Tags(key.RecordId) is { } patch &&
                PlanDirectTags(repository, manifest, change, patch, draftArtists) is Outcome<CatalogFeedChange>.Success preview)
                change = preview.Value;
            var document = ProjectCatalogDocument(target.LocalCatalogId, selected.Revision, change);
            if (category == CatalogCategory.Playlists)
                document["PlaylistRevision"] = (long)selected.EditionCount;
            if (!documents.TryGetValue(category.Value, out var rows))
                documents.Add(category.Value, rows = []);
            rows.Add(key.RecordId, document);
        }
        foreach (var artist in draftArtists.Values)
        {
            if (!documents.TryGetValue(CatalogCategory.Artists, out var rows))
                documents.Add(CatalogCategory.Artists, rows = []);
            rows.Add(artist.RecordId, ProjectCatalogDocument(target.LocalCatalogId, 1L, artist));
        }
        return documents;
    }

    private TrackAvailability DirectTrackAvailability(IDirectPeerRecordRepository repository, DirectPeerPublicIdentity local,
        DirectPeerBaselineProgress progress, DirectPeerCatalogTarget target, Guid track, LocalCatalogMedia media)
    {
        var manifest = progress.Manifest!;
        var selected = ReadDirectTrack(repository, manifest, track);
        if (selected.Change?.Entity is not ReplicaTrack item)
            return TrackAvailability.Unknown;
        if (selected.HasConflict)
            return TrackAvailability.Unavailable;
        if (FindDirectReceivedAudio(target, progress, track, selected) is { } received)
        {
            try
            {
                using var destination = DirectPeerAudioDestination.Open(received.Root, received.RelativePath, createDirectories: false);
                return destination.HasExpectedLength(received.Content.Length) ? TrackAvailability.Downloaded : TrackAvailability.Unavailable;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            { return TrackAvailability.Unavailable; }
        }

        if (manifest.SourceId != local.InstanceId || manifest.LibraryId != target.LocalCatalogId ||
            database.GetCollection<BsonDocument>("catalog_tracks").FindById(track) is not { } owned || owned["LibraryId"].AsGuid != manifest.LibraryId)
            return TrackAvailability.Unavailable;
        var expected = media.Resolve(item.RelativePath);
        var actual = media.Resolve(owned["RelativePath"].AsString);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return expected is (TrackAvailability.Downloaded, { } path) && actual is (TrackAvailability.Downloaded, { } ownPath) &&
            path.Equals(ownPath, comparison) ? TrackAvailability.Downloaded : TrackAvailability.Unavailable;
    }
}
