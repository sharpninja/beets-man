using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbCatalogReader : IQueryHandler<GetRecordingVersionDecision, RecordingVersionDecision>, IRecordingPlaybackSource
{
    /// <inheritdoc />
    public RecordingCatalogScope? ActiveCatalog => Volatile.Read(ref nativeCatalog)?.Rows.Binding is { } binding
        ? new(binding.LibraryId, binding.LocalCatalogId) : null;

    /// <inheritdoc />
    public Task<Outcome<RecordingVersionDecision?>> ResolveOccurrenceAsync(QueueEntry occurrence, RecordingSelectionMode mode,
        Guid? explicitTrack, CancellationToken token)
    {
        return ActiveCatalog is { } expected
            ? ResolveBoundOccurrenceAsync(expected, occurrence, mode, explicitTrack, token)
            : Task.FromResult<Outcome<RecordingVersionDecision?>>(new Outcome<RecordingVersionDecision?>.Success(null));
    }

    /// <inheritdoc />
    public async Task<Outcome<RecordingVersionDecision?>> ResolveBoundOccurrenceAsync(RecordingCatalogScope expected, QueueEntry occurrence,
        RecordingSelectionMode mode, Guid? explicitTrack, CancellationToken token)
    {
        var request = new GetRecordingVersionDecision(expected, occurrence, mode, explicitTrack);
        var decision = await HandleAsync(request, new RequestContext(Guid.NewGuid(), batchScope?.OriginInstanceId), token).ConfigureAwait(false);
        return decision is Outcome<RecordingVersionDecision>.Success { Value: var value }
            ? new Outcome<RecordingVersionDecision?>.Success(value)
            : LiteDbDesktopPlaylistStore.DirectCatalogFailure<RecordingVersionDecision, RecordingVersionDecision?>(decision);
    }

    /// <summary>Resolves the Item, explicit Album, confirmed alternatives and selected file in one captured native read view.</summary>
    /// <remarks>2026-12-27: Do not consult a foreign catalog or inferred album for FR-TRACKVERSION-001#ac-album-precedence and TR-TRACKVERSION-ARCH-001#ac-contract.</remarks>
    public async Task<Outcome<RecordingVersionDecision>> HandleAsync(GetRecordingVersionDecision query, RequestContext context,
        CancellationToken token)
    {
        var snapshot = await ReadRecordingRequestAsync(query, context, verifyLocalFiles: true, token).ConfigureAwait(false);
        return snapshot is Outcome<RecordingVersionRequest>.Success { Value: var request }
            ? new Outcome<RecordingVersionDecision>.Success(RecordingVersionResolver.Resolve(request))
            : LiteDbDesktopPlaylistStore.DirectCatalogFailure<RecordingVersionRequest, RecordingVersionDecision>(snapshot);
    }

    /// <summary>Captures candidate identities from the admitted catalog before Direct playback verifies the files.</summary>
    /// <remarks>2026-12-27: Keep the scoped projection read separate from Direct media verification for TR-TRACKVERSION-ARCH-001#ac-contract.</remarks>
    internal Task<Outcome<RecordingVersionRequest>> ReadRecordingRequestAsync(GetRecordingVersionDecision query, RequestContext context,
        bool verifyLocalFiles, CancellationToken token) => store.ReadAsync<RecordingVersionRequest>(database =>
    {
        var native = Volatile.Read(ref nativeCatalog);
        var direct = batchScope?.NativeDirectCatalog;
        if (native is null || native.Rows.Binding.LibraryId != query.Scope.LibraryId ||
            native.Rows.Binding.LocalCatalogId != query.Scope.LocalCatalogId || context.DirectCatalog != direct ||
            (direct is { } target && (native.Agreement != target.AgreementId || context.OriginInstanceId != batchScope?.OriginInstanceId)))
            return new Outcome<RecordingVersionRequest>.Conflict("recording-catalog-changed", null);

        var current = ReadCatalogDocuments(database, ReadLocalMaintenance(context.OriginInstanceId), native);
        var original = Candidate(query.Occurrence.TrackId, RecordingClassification.Unknown, false);
        var albumResolved = !query.Occurrence.AlbumContextId.HasValue || native.Rows.Albums.ContainsKey(query.Occurrence.AlbumContextId.Value);
        if (original is null || !albumResolved)
            return new Outcome<RecordingVersionRequest>.Success(
                new(query.Scope, query.Occurrence, query.Mode, albumResolved, original, [], null, query.ExplicitTrackId));

        var versions = store.ReadStoredRecordingVersions(query.Scope.LibraryId, query.Occurrence.TrackId);
        var candidates = versions.Relations.Select(relation => Candidate(relation.StableTrackId, relation.Classification, relation.ConfirmationRevision > 0))
            .OfType<RecordingVersionCandidate>();
        return new Outcome<RecordingVersionRequest>.Success(
            new(query.Scope, query.Occurrence, query.Mode, true, original, [.. candidates], versions.PreferredTrackId, query.ExplicitTrackId));

        RecordingVersionCandidate? Candidate(Guid track, RecordingClassification classification, bool verified)
        {
            if (!native.Rows.Tracks.ContainsKey(track) || !current.IncludesTrack(track) || current.Lookup(CatalogCategory.Tracks, track) is not { } row)
                return null;
            var (availability, path) = verifyLocalFiles
                ? ResolveMedia(current, native, track, verifyContent: true) : (TrackAvailability.Unknown, null);
            return new(query.Scope, track, row["AlbumId"].IsGuid ? row["AlbumId"].AsGuid : null,
                availability == TrackAvailability.Downloaded ? path : null, classification, verified);
        }
    }, token);
}
