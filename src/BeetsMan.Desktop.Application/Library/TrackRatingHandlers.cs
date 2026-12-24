using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Validates track rating requests and routes edits through the library's batch lane.</summary>
/// <remarks>2026-11-27: Bind FR-LIBRARY-003#ac-track-rating and ac-rating-batch to the catalog ports for TEST-LIBRARY-005.</remarks>
public sealed class TrackRatingHandlers(LibraryBatchScope scope, ITrackRatingReader reader, ITrackRatingWriter writer, LibraryBatchHandlers batch,
    ITrackRatingReader? hostReader = null, INativeTrackRatingWorkspace? native = null)
    : IQueryHandler<GetTrackRating, TrackRatingState>, ICommandHandler<SetTrackRating, TrackRatingState>
{
    private readonly NativeTrackRatingCommands? nativeCommands = native is null ? null : new(native, batch);
    /// <summary>Registers the typed read and write operations for the owning desktop.</summary>
    public void Register(RequestDispatcher.Builder routes) => routes.RegisterQuery<GetTrackRating, TrackRatingState>(this)
        .RegisterCommand<SetTrackRating, TrackRatingState>(this);

    /// <inheritdoc />
    public async Task<Outcome<TrackRatingState>> HandleAsync(GetTrackRating request, RequestContext context, CancellationToken token)
    {
        if (context.OriginInstanceId != scope.OriginInstanceId)
            return new Outcome<TrackRatingState>.Invalid([new("track-rating-origin-unavailable")]);
        if (request.TrackId == Guid.Empty)
            return Invalid();
        if (nativeCommands is not null && await nativeCommands.TryReadAsync(request, token).ConfigureAwait(false) is { } nativeRating)
            return nativeRating;
        var local = await reader.ReadRatingAsync(scope, request.TrackId, token).ConfigureAwait(false);
        return hostReader is not null && local is Outcome<TrackRatingState>.Success { Value.Stage: null }
            ? await hostReader.ReadRatingAsync(scope, request.TrackId, token).ConfigureAwait(false)
            : local;
    }

    /// <inheritdoc />
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating queries the confirmed native selection before choosing the legacy write path.</remarks>
    public async Task<Outcome<TrackRatingState>> HandleAsync(SetTrackRating request, CommandContext context, CancellationToken token)
    {
        if (request.TrackId == Guid.Empty || request.ExpectedTrackRevision <= 0 || request.Rating is < 1 or > 5)
            return Invalid();
        if (context.Request.OriginInstanceId != scope.OriginInstanceId)
            return new Outcome<TrackRatingState>.Invalid([new("library-batch-origin-unavailable")]);
        if (nativeCommands is not null && await nativeCommands.TrySetAsync(request, context, token).ConfigureAwait(false) is { } nativeRating)
            return nativeRating;
        return await batch.RouteMutationAsync<LibraryBatchChange.TrackRating, TrackRatingState>(context,
            ct => writer.WriteRatingAsync(scope, request, context.OperationId, ct), PrepareAsync,
            staged => staged.Native is null && staged.TrackId == request.TrackId && staged.ExpectedRevision == request.ExpectedTrackRevision && staged.Rating == request.Rating,
            (change, stage) => new(change.TrackId, change.Rating, change.ExpectedRevision, stage), token).ConfigureAwait(false);

        async Task<Outcome<LibraryBatchChange.TrackRating>> PrepareAsync(CancellationToken ct)
        {
            var read = await reader.ReadRatingAsync(scope, request.TrackId, ct).ConfigureAwait(false);
            if (read is not Outcome<TrackRatingState>.Success { Value: var current })
                return LibraryBatchHandlers.CopyFailure<TrackRatingState, LibraryBatchChange.TrackRating>(read);
            return current.TrackRevision != request.ExpectedTrackRevision
                ? new Outcome<LibraryBatchChange.TrackRating>.Conflict("stale-track-rating", current.TrackRevision)
                : new Outcome<LibraryBatchChange.TrackRating>.Success(new(request.TrackId, current.TrackRevision, current.Rating, request.Rating));
        }
    }

    private static Outcome<TrackRatingState> Invalid() => new Outcome<TrackRatingState>.Invalid([new("invalid-track-rating")]);
}
