using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeIntake;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Projects approved native intake and provider choices for the currently selected local library.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag binds scoped Toolkit commands, ordered source outcomes, and exact native intake approval.</remarks>
public sealed partial class NativeIntakeViewModel(PresentationServices services, Guid ownerId) : PresentationViewModel(services, ownerId)
{
    private NativeCatalogScope? catalog;
    private DirectPeerCatalogTarget? directCatalog;
    private (NativeImportApproval Approval, Guid Operation)? applied;

    [ObservableProperty] private NativeImportSourceSelection? selection;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyReviewCommand))]
    private NativeImportReview? review;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyReviewCommand))]
    private NativeImportReceipt? receipt;

    /// <summary>Starts a fresh projection epoch when the workspace changes native catalog.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag prevents an old source or provider result from opening under another selected library.</remarks>
    internal void SelectCatalog(NativeCatalogScope? selected, DirectPeerCatalogTarget? direct)
    {
        if (catalog == selected && directCatalog == direct)
            return;
        catalog = selected;
        directCatalog = direct;
        Activate(Scope.OwnerId);
        Selection = null;
        Review = null;
        Receipt = null;
        applied = null;
    }

    /// <inheritdoc />
    protected override DirectPeerCatalogTarget? CatalogForRequest(object request) => directCatalog;

    /// <summary>Opens the existing native picker for the selected source kind.</summary>
    [RelayCommand]
    private Task PickSourcesAsync(NativeImportPickerKind kind, CancellationToken token) =>
        SelectSourcesAsync(new(Scope.OwnerId, Picker: kind), token);

    /// <summary>Retains the exact dropped paths for a new review.</summary>
    [RelayCommand]
    private Task DropSourcesAsync(ImmutableArray<string> paths, CancellationToken token) => paths.IsDefaultOrEmpty
        ? Task.CompletedTask : SelectSourcesAsync(new(Scope.OwnerId, paths), token);

    /// <summary>Starts review from the exact selected source, verified media producer, or scoped existing tracks.</summary>
    [RelayCommand]
    private Task BeginReviewAsync(NativeImportInput? source, CancellationToken token) => source is not null && catalog is not null && CanWrite
        ? WriteAsync(new BeginNativeImport(Scope.OwnerId, source), ReplaceReview, token, blocksInteraction: true)
        : Task.CompletedTask;

    /// <summary>Updates exact source decisions and an optional one-time provider choice.</summary>
    [RelayCommand]
    private Task ReviseReviewAsync(ReviseNativeImport? request, CancellationToken token) =>
        request is not null && CanWrite && Matches(request.ReviewId, request.ExpectedRevision)
            ? WriteAsync(request, ReplaceReview, token, accepts: _ => Matches(request.ReviewId, request.ExpectedRevision),
                blocksInteraction: true)
            : Task.CompletedTask;

    /// <summary>Applies the current issued approval and keeps the original operation on a resumed click.</summary>
    [RelayCommand(CanExecute = nameof(CanApplyReview))]
    private Task ApplyReviewAsync(CancellationToken token)
    {
        if (Review?.Approval is not { } approval || !CanApplyReview())
            return Task.CompletedTask;
        var operation = applied is { } prior && prior.Approval == approval ? prior.Operation : Guid.NewGuid();
        applied = (approval, operation);
        return WriteAsync(new ApplyNativeImport(approval), PresentReceipt, token,
            accepts: value => value.Approval == approval && value.OperationId == operation && Review?.Approval == approval,
            blocksInteraction: true, operationId: operation);
    }

    /// <summary>Reloads the selected retained review and any already verified outcomes.</summary>
    [RelayCommand]
    private Task LoadReviewAsync(Guid reviewId, CancellationToken token) => reviewId != Guid.Empty && catalog is not null && !IsWriting
        ? ReadAsync(new GetNativeImport(reviewId), "native-intake-review", snapshot =>
        {
            Review = snapshot.Review;
            Receipt = snapshot.Receipt;
        }, token, accepts: value => value.Review.Id == reviewId)
        : Task.CompletedTask;

    /// <summary>Opens a revised review for only the failed sources the listener selected.</summary>
    [RelayCommand]
    private Task ReviewFailuresAsync(ImmutableArray<Guid> failedSourceIds, CancellationToken token) =>
        Review is { } current && Receipt is not null && !failedSourceIds.IsDefaultOrEmpty && CanWrite
            ? WriteAsync(new ReviewFailedNativeImport(current.Id, current.Revision, failedSourceIds), ReplaceReview, token, blocksInteraction: true)
            : Task.CompletedTask;

    /// <inheritdoc />
    protected override void OnWriteAvailabilityChanged() => ApplyReviewCommand.NotifyCanExecuteChanged();

    /// <summary>Routes the source capture and clears the old review only after capture is accepted.</summary>
    private Task SelectSourcesAsync(SelectNativeImportSources command, CancellationToken token) => catalog is not null && CanWrite
        ? WriteAsync(command, result =>
        {
            Selection = result;
            Review = null;
            Receipt = null;
            applied = null;
            DiscardQuery("native-intake-review");
        }, token, blocksInteraction: true)
        : Task.CompletedTask;

    /// <summary>Checks the exact review edition shown in the owning view.</summary>
    private bool Matches(Guid id, long revision) => Review is { } current && current.Id == id && current.Revision == revision;

    /// <summary>Requires a current approval and no pending write before native import.</summary>
    private bool CanApplyReview() => catalog is not null && CanWrite && Review?.Approval is not null && Receipt is null;

    /// <summary>Installs a replacement review with its own immutable approval and response scope.</summary>
    private void ReplaceReview(NativeImportReview next)
    {
        DiscardQuery("native-intake-review");
        Receipt = null;
        applied = null;
        Review = next;
    }

    /// <summary>Projects the exact receipt and informs the existing local batch surface about a private stage.</summary>
    private void PresentReceipt(NativeImportReceipt value)
    {
        Receipt = value;
        if (value.BatchStage is { } stage)
            Services.PresentBatchStage(stage);
    }
}
