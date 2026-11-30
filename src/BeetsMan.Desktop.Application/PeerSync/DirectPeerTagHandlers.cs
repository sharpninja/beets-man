using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Reads and publishes metadata records within the selected local catalog.</summary>
/// <remarks>2026-11-30: Define shared metadata reads and durable job receipts for FR-PEERSYNC-001#ac-committed-records.</remarks>
public interface IDirectPeerTrackTags
{
    /// <summary>Reads the visible committed version of a track's metadata.</summary>
    Task<Outcome<TrackTagSnapshot>> ReadAsync(Guid track, CancellationToken token);

    /// <summary>Commits the exact reviewed metadata patch and stores its original receipt.</summary>
    Task<Outcome<LibraryJobReceipt>> WriteAsync(Guid track, long expectedRevision, ImmutableSortedDictionary<string, string?> patch,
        Guid operation, CancellationToken token);

    /// <summary>Reads the durable publication state for an admitted metadata edit.</summary>
    Task<Outcome<LibraryJobStatus>> ReadJobAsync(Guid job, CancellationToken token);
}

/// <summary>Routes the existing tag editor commands through the selected direct catalog and its private batch.</summary>
/// <remarks>2026-11-30: Apply review, revert and approved publication for FR-LIBRARY-002#ac-batch-local and FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed class DirectPeerTagHandlers(Guid localCatalog, IDirectPeerTrackTags tags, LibraryBatchHandlers batches) :
    IQueryHandler<GetTrackTags, TrackTagSnapshot>, ICommandHandler<EditTrackTags, LibraryJobReceipt>, IQueryHandler<GetLibraryJob, LibraryJobStatus>
{
    /// <summary>Registers the ordinary tag editor and job requests for the selected catalog.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes.RegisterQuery<GetTrackTags, TrackTagSnapshot>(this)
        .RegisterCommand<EditTrackTags, LibraryJobReceipt>(this).RegisterQuery<GetLibraryJob, LibraryJobStatus>(this);

    /// <inheritdoc />
    public async Task<Outcome<TrackTagSnapshot>> HandleAsync(GetTrackTags query, RequestContext context, CancellationToken token)
    {
        var stages = await batches.ReadTrackChangesAsync(query.TrackId, context, token).ConfigureAwait(false);
        if (stages is not Outcome<LibraryBatchHandlers.TrackBatchOverlay?>.Success { Value: var pending })
            return LibraryBatchHandlers.CopyFailure<LibraryBatchHandlers.TrackBatchOverlay?, TrackTagSnapshot>(stages);
        if (pending is null || pending.Changes.IsEmpty)
            return await tags.ReadAsync(query.TrackId, token).ConfigureAwait(false);
        var first = pending.Changes[0];
        return new Outcome<TrackTagSnapshot>.Success(new(query.TrackId, first.ExpectedRevision,
            TrackTagPatch.Apply(first.Before, pending.Changes.SelectMany(edit => edit.Changes)), pending.BatchId));
    }

    /// <inheritdoc />
    public Task<Outcome<LibraryJobReceipt>> HandleAsync(EditTrackTags command, CommandContext context, CancellationToken token)
    {
        if (command.TrackId == Guid.Empty || command.ExpectedCatalogRevision <= 0 || TrackTagPatch.Normalize(command.TagChanges) is not { } patch)
            return Task.FromResult<Outcome<LibraryJobReceipt>>(new Outcome<LibraryJobReceipt>.Invalid([new("invalid-track-tag-edit")]));
        return batches.RouteMutationAsync<LibraryBatchChange.TrackTags, LibraryJobReceipt>(context,
            ct => tags.WriteAsync(command.TrackId, command.ExpectedCatalogRevision, patch, context.OperationId, ct),
            PrepareAsync, stored => stored.TrackId == command.TrackId && stored.ExpectedRevision == command.ExpectedCatalogRevision &&
                stored.Changes.SequenceEqual(patch), (_, stage) => new(Guid.Empty, localCatalog, 0, stage), token);

        async Task<Outcome<LibraryBatchChange.TrackTags>> PrepareAsync(CancellationToken ct)
        {
            var current = await HandleAsync(new GetTrackTags(command.TrackId), context.Request, ct).ConfigureAwait(false);
            if (current is not Outcome<TrackTagSnapshot>.Success { Value: var snapshot })
                return LibraryBatchHandlers.CopyFailure<TrackTagSnapshot, LibraryBatchChange.TrackTags>(current);
            return snapshot.CatalogRevision == command.ExpectedCatalogRevision ? new Outcome<LibraryBatchChange.TrackTags>.Success(
                new(command.TrackId, snapshot.CatalogRevision, snapshot.Tags.ToImmutableSortedDictionary(StringComparer.Ordinal), patch)) :
                new Outcome<LibraryBatchChange.TrackTags>.Conflict("stale-track-tags", snapshot.CatalogRevision);
        }
    }

    /// <inheritdoc />
    public Task<Outcome<LibraryJobStatus>> HandleAsync(GetLibraryJob query, RequestContext context, CancellationToken token) =>
        tags.ReadJobAsync(query.JobId, token);
}
