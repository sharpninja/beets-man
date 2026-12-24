using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Identifies the observed native track, owning binding revision and, when applicable, exact active replica baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating and FR-LIBRARYREPLICA-001#ac-local-review fence stars to the selected native Item and recipient.</remarks>
public sealed record NativeTrackRatingSelection(NativeTrackRatingTarget Track, Guid ProfileId, long BindingRevision, Guid? AgreementId, Guid? SnapshotId);

/// <summary>Retains the owning rating state before the ordered local batch proposals.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-003#ac-rating-batch distinguishes absent rating from an accepted explicit clear.</remarks>
public sealed record NativeTrackRatingReview(NativeTrackRatingSelection Selection, NativeAcceptedTrackRating? BeforeAccepted);

/// <summary>Returns the scoped working stars with their exact retained accepted baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-003#ac-rating-batch preserves the existing private review overlay and native expected revision.</remarks>
public sealed record SelectedNativeTrackRating(TrackRatingState Working, NativeTrackRatingReview Review);

/// <summary>Owns stars on the selected native catalog or reports that the legacy catalog remains selected.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories avoids writing native tags or a legacy projection for a native rating.</remarks>
public interface INativeTrackRatingWorkspace
{
    Task<Outcome<SelectedNativeTrackRating?>> ReadSelectedAsync(Guid track, bool writable, CancellationToken token);
    Task<Outcome<TrackRatingState>> WriteSelectedAsync(NativeTrackRatingSelection selection, SetTrackRating command, Guid operation, CancellationToken token);
}

/// <summary>Preflights exact native rating ownership on a sealed local review before independent physical metadata effects.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit keeps accepted rating effects in the owning batch finalization transaction.</remarks>
public interface INativeTrackRatingBatchStore
{
    Task<Outcome<long>> PrepareSelectedNativeRatingBatchAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid operation, CancellationToken token);
}

internal sealed class NativeTrackRatingCommands(INativeTrackRatingWorkspace owner, LibraryBatchHandlers batches)
{
    /// <summary>Uses the selected native Item's accepted stars and batch overlay without consulting a remote catalog.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating supports the native workspace while offline or while unrelated media is absent.</remarks>
    internal async Task<Outcome<TrackRatingState>?> TryReadAsync(GetTrackRating request, CancellationToken token)
    {
        var read = await owner.ReadSelectedAsync(request.TrackId, false, token).ConfigureAwait(false);
        return read is Outcome<SelectedNativeTrackRating?>.Success { Value: var selected }
            ? selected is null ? null : new Outcome<TrackRatingState>.Success(selected.Working)
            : LibraryBatchHandlers.CopyFailure<SelectedNativeTrackRating?, TrackRatingState>(read);
    }

    /// <summary>Routes native stars through the same batch toggle as other library mutations.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-local stages only typed local app-owned intent during review and validates replay against that exact item.</remarks>
    internal async Task<Outcome<TrackRatingState>?> TrySetAsync(SetTrackRating request, CommandContext context, CancellationToken token)
    {
        var read = await owner.ReadSelectedAsync(request.TrackId, true, token).ConfigureAwait(false);
        if (read is not Outcome<SelectedNativeTrackRating?>.Success { Value: var selected })
            return LibraryBatchHandlers.CopyFailure<SelectedNativeTrackRating?, TrackRatingState>(read);
        if (selected is null)
            return null;
        var identity = selected.Review.Selection;
        return await batches.RouteMutationAsync<LibraryBatchChange.TrackRating, TrackRatingState>(context,
            ct => owner.WriteSelectedAsync(identity, request, context.OperationId, ct),
            ct => PrepareAsync(identity, request, ct),
            saved => saved.Native?.Selection == identity && saved.TrackId == request.TrackId &&
                saved.ExpectedRevision == request.ExpectedTrackRevision && saved.Rating == request.Rating,
            (change, receipt) => new(change.TrackId, change.Rating, change.ExpectedRevision, receipt), token).ConfigureAwait(false);
    }

    /// <summary>Revalidates current owning state inside the existing batch mutation lane before staging.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-rating-batch refuses a stale revision, changed active binding or lost peer approval.</remarks>
    private async Task<Outcome<LibraryBatchChange.TrackRating>> PrepareAsync(NativeTrackRatingSelection identity, SetTrackRating request, CancellationToken token)
    {
        var read = await owner.ReadSelectedAsync(request.TrackId, true, token).ConfigureAwait(false);
        if (read is not Outcome<SelectedNativeTrackRating?>.Success { Value: var proposed })
            return LibraryBatchHandlers.CopyFailure<SelectedNativeTrackRating?, LibraryBatchChange.TrackRating>(read);
        if (proposed is null || proposed.Review.Selection != identity)
            return new Outcome<LibraryBatchChange.TrackRating>.Conflict("native-track-rating-binding-changed", null);
        return proposed.Working.TrackRevision == request.ExpectedTrackRevision
            ? new Outcome<LibraryBatchChange.TrackRating>.Success(new(request.TrackId, request.ExpectedTrackRevision, proposed.Working.Rating, request.Rating, proposed.Review))
            : new Outcome<LibraryBatchChange.TrackRating>.Conflict("stale-track-rating", proposed.Working.TrackRevision);
    }
}
