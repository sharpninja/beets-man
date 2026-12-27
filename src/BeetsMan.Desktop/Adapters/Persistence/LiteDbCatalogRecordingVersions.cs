using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbCatalogReader : IQueryHandler<GetRecordingVersionDecision, RecordingVersionDecision>, IRecordingPlaybackSource
{
    /// <inheritdoc />
    public async Task<Outcome<RecordingVersionDecision?>> ResolveOccurrenceAsync(QueueEntry occurrence, RecordingSelectionMode mode,
        Guid? explicitTrack, CancellationToken token)
    {
        var active = Volatile.Read(ref nativeCatalog);
        if (active is null)
            return new Outcome<RecordingVersionDecision?>.Success(null);
        var binding = active.Rows.Binding;
        var request = new GetRecordingVersionDecision(new(binding.LibraryId, binding.LocalCatalogId), occurrence, mode, explicitTrack);
        var decision = await HandleAsync(request, new RequestContext(Guid.NewGuid(), batchScope?.OriginInstanceId), token).ConfigureAwait(false);
        return decision is Outcome<RecordingVersionDecision>.Success { Value: var value }
            ? new Outcome<RecordingVersionDecision?>.Success(value)
            : LiteDbDesktopPlaylistStore.DirectCatalogFailure<RecordingVersionDecision, RecordingVersionDecision?>(decision);
    }

    /// <summary>Resolves the Item, explicit Album, confirmed alternatives and selected file in one captured native read view.</summary>
    /// <remarks>2026-12-27: Do not consult a foreign catalog or inferred album for FR-TRACKVERSION-001#ac-album-precedence and TR-TRACKVERSION-ARCH-001#ac-contract.</remarks>
    public Task<Outcome<RecordingVersionDecision>> HandleAsync(GetRecordingVersionDecision query, RequestContext context,
        CancellationToken token) => store.ReadAsync<RecordingVersionDecision>(database =>
    {
        var native = Volatile.Read(ref nativeCatalog);
        if (native is null || native.Rows.Binding.LibraryId != query.Scope.LibraryId ||
            native.Rows.Binding.LocalCatalogId != query.Scope.LocalCatalogId)
            return new Outcome<RecordingVersionDecision>.Conflict("recording-catalog-changed", null);

        var current = ReadCatalogDocuments(database, ReadLocalMaintenance(context.OriginInstanceId), native);
        var original = Candidate(query.Occurrence.TrackId, RecordingClassification.Unknown, false);
        var albumResolved = !query.Occurrence.AlbumContextId.HasValue || native.Rows.Albums.ContainsKey(query.Occurrence.AlbumContextId.Value);
        if (original is null || !albumResolved)
            return new Outcome<RecordingVersionDecision>.Success(RecordingVersionResolver.Resolve(
                new(query.Scope, query.Occurrence, query.Mode, albumResolved, original, [], null, query.ExplicitTrackId)));

        var versions = store.ReadStoredRecordingVersions(query.Scope.LibraryId, query.Occurrence.TrackId);
        var candidates = versions.Relations.Select(relation => Candidate(relation.StableTrackId, relation.Classification, relation.ConfirmationRevision > 0))
            .OfType<RecordingVersionCandidate>();
        return new Outcome<RecordingVersionDecision>.Success(RecordingVersionResolver.Resolve(
            new(query.Scope, query.Occurrence, query.Mode, true, original, [.. candidates], versions.PreferredTrackId, query.ExplicitTrackId)));

        RecordingVersionCandidate? Candidate(Guid track, RecordingClassification classification, bool verified)
        {
            if (!native.Rows.Tracks.ContainsKey(track) || !current.IncludesTrack(track) || current.Lookup(CatalogCategory.Tracks, track) is not { } row)
                return null;
            var (availability, path) = ResolveMedia(current, native, track, verifyContent: true);
            return new(query.Scope, track, row["AlbumId"].IsGuid ? row["AlbumId"].AsGuid : null,
                availability == TrackAvailability.Downloaded ? path : null, classification, verified);
        }
    }, token);
}
