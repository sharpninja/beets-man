using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

public sealed partial class LibraryViewModel
{
    private ImmutableDictionary<Guid, TrackRatingState> ratings = ImmutableDictionary<Guid, TrackRatingState>.Empty;
    private LibraryBatchMode? ratingBatchMode;
    private Guid? attemptedRatingTrack;

    /// <summary>Gets exact accepted or staged values while the visible catalog catches up.</summary>
    /// <remarks>2026-11-27: Project one rating to every occurrence for FR-LIBRARY-003#ac-track-rating and ac-rating-batch.</remarks>
    public ImmutableDictionary<Guid, TrackRatingState> Ratings => ratings;

    /// <summary>Gets the track whose stale rating must be refreshed before it can be changed.</summary>
    /// <remarks>2026-11-27: Bind the explicit Reload track action in STB03 for FR-LIBRARY-003#ac-track-rating.</remarks>
    public Guid? StaleRatingTrack => RatingFailure?.Code == "stale-track-rating" ? attemptedRatingTrack : null;

    /// <summary>Exposes only failures from the rating command or its exact-track refresh.</summary>
    internal PresentationFailure? RatingFailure => Failure is { RequestType: var request } failed &&
        (request == typeof(SetTrackRating) || request == typeof(GetTrackRating)) ? failed : null;

    /// <summary>Applies the exact command parameter created by the activated star or Clear rating action.</summary>
    /// <remarks>2026-11-27: Preserve the prior accepted rating on failure and use the standard scoped retry for FR-LIBRARY-003#ac-track-rating.</remarks>
    [RelayCommand(CanExecute = nameof(CanSetRating))]
    private Task SetRatingAsync(SetTrackRating? edit, CancellationToken token)
    {
        if (edit is null || !CanSetRating(edit))
            return Task.CompletedTask;
        attemptedRatingTrack = edit.TrackId;
        return WriteAsync(edit, incoming =>
        {
            ApplyRating(incoming);
            if (incoming.Stage is { } stage)
                Services.PresentBatchStage(stage);
        }, token, incoming => incoming.TrackId == edit.TrackId && incoming.Rating == edit.Rating &&
            (incoming.Stage is null ? incoming.TrackRevision > edit.ExpectedTrackRevision :
                incoming.TrackRevision == edit.ExpectedTrackRevision && incoming.Stage.Version.BatchId == ratingBatchMode?.BatchId),
            writeOwner: Scope.OwnerId);
    }

    /// <summary>Requests the newest rating for the conflicted track while preserving the grid and playback.</summary>
    /// <remarks>2026-11-27: Recover a stale rating through its typed query for FR-LIBRARY-003#ac-track-rating.</remarks>
    [RelayCommand]
    private Task ReloadRatingAsync(Guid trackId, CancellationToken token) => ReadAsync(new GetTrackRating(trackId), $"rating-{trackId:N}",
        ApplyRating, token, incoming => incoming.TrackId == trackId && FindVisibleTrack(trackId) is not null &&
            incoming.TrackRevision >= (Ratings.GetValueOrDefault(trackId)?.TrackRevision ?? 0));

    /// <summary>Retries the current rating action with its original intent and operation.</summary>
    [RelayCommand]
    private Task RetryRatingAsync(CancellationToken token) => RatingFailure?.Retry?.Invoke(token) ?? Task.CompletedTask;

    /// <summary>Returns the latest value and revision for this exact track occurrence.</summary>
    /// <remarks>2026-11-27: Use the same source data for keyboard and pointer edits for FR-LIBRARY-003#ac-track-rating.</remarks>
    internal TrackRatingState EffectiveRating(CatalogRow row) =>
        Ratings.GetValueOrDefault(row.Id) is { } accepted && accepted.TrackRevision >= row.TrackRevision
            ? accepted : new(row.Id, row.Rating, row.TrackRevision);

    /// <summary>Refreshes the grid after the pending batch is resolved.</summary>
    /// <remarks>2026-11-27: Revert reveals the committed rating and keeps the current catalog criteria for FR-LIBRARY-003#ac-rating-batch.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query retains native terms and explicit header sort after resolving the batch.</remarks>
    /// <remarks>2026-12-15: FR-LIBRARY-003#ac-rating-batch applies a mode change only to the matching active catalog.</remarks>
    internal void ReceiveRatingBatchMode(LibraryBatchMode mode, DirectPeerCatalogTarget? catalog)
    {
        if (selectedCatalog != catalog)
            return;
        var prior = ratingBatchMode;
        ratingBatchMode = mode;
        SetRatingCommand.NotifyCanExecuteChanged();
        if (prior is not { BatchId: { } previous, ChangeCount: > 0 } || previous == mode.BatchId)
            return;
        var staged = Ratings.Where(item => item.Value.Stage?.Version.BatchId == previous).Select(item => item.Key);
        SetProperty(ref ratings, Ratings.RemoveRange(staged), nameof(Ratings));
        if (RequestedMusicView is not null)
            _ = RefreshRequestedMusicGridAsync(CancellationToken.None);
        else if (Page is { } current)
            _ = LoadAsync(current.Category, current.Filter, current.Sort, null, CancellationToken.None);
    }

    /// <summary>Keeps the reviewed ratings accepted until the origin receives the published catalog revision.</summary>
    /// <remarks>2026-11-27: Project FR-LIBRARY-003#ac-rating-batch acknowledgment before the asynchronous feed catches up.</remarks>
    internal void ReceiveRatingBatchCommit(LibraryBatchCommitReceipt receipt, LibraryBatchReview? review)
    {
        if (review?.Version != receipt.Version)
            return;
        foreach (var rating in review.Entries.Select(entry => entry.Change).OfType<LibraryBatchChange.TrackRating>())
            ApplyRating(new(rating.TrackId, rating.Rating, receipt.CatalogRevision));
    }

    private bool CanSetRating(SetTrackRating? edit) => IsActive && ratingBatchMode?.IsCommitting != true &&
        edit is { TrackId: var id, ExpectedTrackRevision: > 0 } && FindVisibleTrack(id) is { } row &&
        EffectiveRating(row).TrackRevision == edit.ExpectedTrackRevision;

    private CatalogRow? FindVisibleTrack(Guid id)
    {
        if (RequestedMusicView is null)
            return Page is { Category: CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search } current
                ? current.Rows.FirstOrDefault(row => row.Id == id) : null;
        return HasActionableMusicResult ? musicRowsByTrack.GetValueOrDefault(id) ?? musicRatingMetadata.GetValueOrDefault(id) : null;
    }

    private void ApplyRating(TrackRatingState state) => SetProperty(ref ratings, Ratings.SetItem(state.TrackId, state), nameof(Ratings));

    /// <summary>Expires pending rating feedback when the Library changes catalog.</summary>
    /// <remarks>2026-11-30: Avoid carrying prior same-ID track revisions across catalogs for FR-DISPATCH-001#ac-update.</remarks>
    private void ResetRatingScope()
    {
        ratingBatchMode = null;
        attemptedRatingTrack = null;
        SetProperty(ref ratings, ImmutableDictionary<Guid, TrackRatingState>.Empty, nameof(Ratings));
    }

    private void SettleRatingProjections(CatalogPage incoming)
    {
        var confirmed = incoming.Rows.Where(row => Ratings.TryGetValue(row.Id, out var accepted) &&
            row.TrackRevision >= accepted.TrackRevision && (accepted.Stage is null || accepted.Rating == row.Rating)).Select(row => row.Id);
        SetProperty(ref ratings, Ratings.RemoveRange(confirmed), nameof(Ratings));
        SetRatingCommand.NotifyCanExecuteChanged();
    }
}
