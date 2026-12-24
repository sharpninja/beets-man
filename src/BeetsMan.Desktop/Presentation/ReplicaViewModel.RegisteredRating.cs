using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

public sealed partial class ReplicaViewModel
{
    private const string RegisteredRatingSlot = "registered-rating-conflict";

    [ObservableProperty] private RegisteredNativeRatingConflictReview? registeredRatingReview;
    [ObservableProperty] private bool isRegisteredRatingReviewOpen;

    internal RegisteredNativeRatingConflictReview? CurrentRegisteredRatingReview =>
        RegisteredRatingReview is { } review && SelectedRatingScope() is { } selected && Matches(review, selected) ? review : null;

    internal string? RegisteredRatingTrackTitle =>
        CurrentRegisteredRatingReview is { } review ? readRegisteredRatingTrackTitle?.Invoke(review.Original.StableTrackId) : null;

    internal void RecheckRegisteredRatingSelection()
    {
        NotifyNativeCopyCommands();
        if (RegisteredRatingReview is not null && CurrentRegisteredRatingReview is null)
        {
            DiscardQuery(RegisteredRatingSlot);
            ApplyRegisteredRatingReview(null);
            ClearRatingDecisionFeedback();
        }
    }

    [RelayCommand]
    private void OpenRegisteredRatingReview()
    {
        if (CurrentRegisteredRatingReview is not null)
            IsRegisteredRatingReviewOpen = true;
    }

    [RelayCommand]
    private void DeferRegisteredRatingReview() => IsRegisteredRatingReviewOpen = false;

    [RelayCommand(CanExecute = nameof(CanResolveRegisteredRating))]
    private Task ResolveRegisteredRatingAsync(ResolveRegisteredNativeRatingConflict? decision, CancellationToken token) =>
        decision is not null && CanResolveRegisteredRating(decision) ? SubmitRegisteredRatingAsync(decision, Guid.NewGuid(), token) : Task.CompletedTask;

    private Task SubmitRegisteredRatingAsync(ResolveRegisteredNativeRatingConflict decision, Guid operation, CancellationToken token)
    {
        if (decision.Expected.Host is not { } host || SelectedRatingScope() is not { } selected ||
            CurrentRegisteredRatingReview != decision.Expected)
            return Task.CompletedTask;
        var verified = new ResolveRegisteredNativeRatingCompetition(decision.Expected.Scope, host, decision.Expected.Local, operation, decision.Choice);
        DiscardQuery(RegisteredRatingSlot);
        return WriteAsync(decision, _ => ApplyRegisteredRatingReview(null), token,
            settlement => SelectedRatingScope() == selected && CurrentRegisteredRatingReview == decision.Expected &&
                RegisteredNativeRatingConflictJson.IsSettlement(verified, InstanceId, settlement),
            blocksInteraction: true, operationId: operation, afterResult: async () =>
            {
                if (SelectedRatingScope() == selected)
                    await RefreshRegisteredRatingReviewAsync(token, preserveFailure: true).ConfigureAwait(false);
                else
                    ClearRatingDecisionFeedback();
            });
    }

    private bool CanResolveRegisteredRating(ResolveRegisteredNativeRatingConflict? decision) =>
        IsRegisteredRatingReviewOpen && CanWrite && !IsInteractionBlocked &&
        decision is { Expected: { IsAwaitingHost: false, Host: not null } review,
            Choice: RegisteredNativeAppConflictChoice.KeepHost or RegisteredNativeAppConflictChoice.KeepLocal } &&
        CurrentRegisteredRatingReview == review;

    [RelayCommand(CanExecute = nameof(CanRetryRegisteredRating))]
    private Task RetryRegisteredRatingAsync(RegisteredNativeRatingConflictReview? review, CancellationToken token) =>
        review?.PreparedDecision is { } prepared && CanRetryRegisteredRating(review)
            ? SubmitRegisteredRatingAsync(new(review, prepared.Choice), prepared.OperationId, token)
            : Task.CompletedTask;

    private bool CanRetryRegisteredRating(RegisteredNativeRatingConflictReview? review) =>
        CanWrite && !IsInteractionBlocked && review is { IsAwaitingHost: true, Host: not null, PreparedDecision: { } prepared } &&
        prepared.OperationId != Guid.Empty && CurrentRegisteredRatingReview == review;

    private async Task RefreshStatusAndRegisteredRatingAsync(CancellationToken token)
    {
        await ReadAsync(new GetReplicationStatus(RegisteredLibraryId, InstanceId), "replication", ApplyState, token, Accepts);
        await RefreshRegisteredRatingReviewAsync(token, preserveFailure: true).ConfigureAwait(false);
    }

    private async Task RetrySyncAndRegisteredRatingAsync(CancellationToken token)
    {
        await RecoverAsync(ReplicaRecoveryMode.Incremental, token);
        await RefreshRegisteredRatingReviewAsync(token, preserveFailure: true).ConfigureAwait(false);
    }

    private Task RefreshRegisteredRatingReviewAsync(CancellationToken token, bool preserveFailure)
    {
        RecheckRegisteredRatingSelection();
        if (SelectedRatingScope() is not { } selected)
            return Task.CompletedTask;
        return ReadAsync(new GetRegisteredNativeRatingConflict(RegisteredLibraryId, InstanceId), RegisteredRatingSlot, ApplyRegisteredRatingReview, token,
            review => SelectedRatingScope() == selected && (review is null || Matches(review, selected)), preserveFailure);
    }

    private void ApplyRegisteredRatingReview(RegisteredNativeRatingConflictReview? next)
    {
        if (next is null || RegisteredRatingReview?.Original != next.Original || RegisteredRatingReview?.Scope != next.Scope)
            IsRegisteredRatingReviewOpen = false;
        RegisteredRatingReview = next;
        NotifyRegisteredRatingCommands();
    }

    private void ClearRatingDecisionFeedback()
    {
        if (Failure?.RequestType == typeof(ResolveRegisteredNativeRatingConflict))
            ClearFailure();
    }

    private (Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)? SelectedRatingScope() => registeredRatingSelection?.Invoke();

    private bool Matches(RegisteredNativeRatingConflictReview review, (Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId) selected) =>
        review.Scope.Enrollment.LibraryId == RegisteredLibraryId &&
        (review.Scope.Enrollment.AgreementId, review.Scope.SnapshotId, review.Scope.LocalCatalogId) == selected;

    protected override void OnWriteAvailabilityChanged()
    {
        NotifyRegisteredRatingCommands();
        NotifyNativeCopyCommands();
    }

    private void NotifyRegisteredRatingCommands()
    {
        ResolveRegisteredRatingCommand.NotifyCanExecuteChanged();
        RetryRegisteredRatingCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsRegisteredRatingReviewOpenChanged(bool value) => ResolveRegisteredRatingCommand.NotifyCanExecuteChanged();
}
