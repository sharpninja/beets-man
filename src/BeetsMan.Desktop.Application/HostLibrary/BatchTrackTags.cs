using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.HostLibrary;

/// <summary>Uses the cached baseline and ordered stage entries to present unpublished tag edits.</summary>
/// <remarks>2026-11-24: Overlay and restore local tag edits for FR-LIBRARY-002#ac-batch-local and ac-batch-revert.</remarks>
public sealed partial class ImportIntakeHandlers
{
    private async Task<Outcome<TrackTagSnapshot>> ReadWithBatchAsync(LibraryBatchHandlers batch, GetTrackTags request, RequestContext context,
        CancellationToken token)
    {
        var staged = await batch.ReadTrackChangesAsync(request.TrackId, context, token).ConfigureAwait(false);
        if (staged is not Outcome<LibraryBatchHandlers.TrackBatchOverlay?>.Success { Value: var changes })
            return LibraryBatchHandlers.CopyFailure<LibraryBatchHandlers.TrackBatchOverlay?, TrackTagSnapshot>(staged);
        return changes is { } pending ? await ProjectLocalTagsAsync(request.TrackId, pending, token).ConfigureAwait(false) :
            await host.ReadTagsAsync(request, context, token).ConfigureAwait(false);
    }

    private async Task<Outcome<LibraryBatchChange.TrackTags>> PrepareTagEditAsync(LibraryBatchHandlers batch, EditTrackTags request,
        RequestContext context, CancellationToken token)
    {
        var changes = TrackTagPatch.Normalize(request.TagChanges);
        if (request.TrackId == Guid.Empty || request.ExpectedCatalogRevision <= 0 || changes is null)
            return new Outcome<LibraryBatchChange.TrackTags>.Invalid([new("invalid-track-tag-edit")]);

        var baseline = await ReadWithBatchAsync(batch, new(request.TrackId), context, token).ConfigureAwait(false);
        if (baseline is not Outcome<TrackTagSnapshot>.Success { Value: var snapshot })
            return LibraryBatchHandlers.CopyFailure<TrackTagSnapshot, LibraryBatchChange.TrackTags>(baseline);
        if (snapshot.CatalogRevision != request.ExpectedCatalogRevision)
            return new Outcome<LibraryBatchChange.TrackTags>.Conflict("stale-track-tags", snapshot.CatalogRevision);
        return new Outcome<LibraryBatchChange.TrackTags>.Success(new(request.TrackId, snapshot.CatalogRevision,
            snapshot.Tags.ToImmutableSortedDictionary(StringComparer.Ordinal), changes));
    }

    private Task<Outcome<TrackTagSnapshot>> ProjectLocalTagsAsync(Guid trackId, LibraryBatchHandlers.TrackBatchOverlay pending, CancellationToken token)
    {
        if (pending.Changes.IsEmpty)
            return cachedTags?.ReadCachedTrackTagsAsync(trackId, token) ??
                Task.FromResult<Outcome<TrackTagSnapshot>>(new Outcome<TrackTagSnapshot>.DependencyFailure("cached-track-tags-unavailable", true));
        var first = pending.Changes[0];
        var tags = TrackTagPatch.Apply(first.Before, pending.Changes.SelectMany(edit => edit.Changes));
        return Task.FromResult<Outcome<TrackTagSnapshot>>(new Outcome<TrackTagSnapshot>.Success(new(trackId, first.ExpectedRevision, tags, pending.BatchId)));
    }

    private static bool SameTags(ImmutableSortedDictionary<string, string?> stored, ImmutableDictionary<string, string?> request) =>
        TrackTagPatch.Normalize(request) is { } normalized && stored.SequenceEqual(normalized);
}
