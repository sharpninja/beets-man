using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Identifies the exact retained variants shown for an enrolled Direct replica.</summary>
public abstract record DirectNativeConflictReview
{
    public sealed record Metadata(DirectNativeMetadataConflict Conflict) : DirectNativeConflictReview;
    public sealed record AppRecords(DirectNativeAppRecordConflict Conflict) : DirectNativeConflictReview;
    public sealed record Rating(DirectNativeRatingConflict Conflict) : DirectNativeConflictReview;
}

/// <summary>Approves one of the displayed variants for the complete reviewed conflict.</summary>
public sealed record DirectNativeConflictDecision(DirectNativeConflictReview Review, DirectNativeMetadataChoice Choice);

/// <summary>Reports whether the approved local value still needs confirmation by the other desktop.</summary>
public sealed record DirectNativeConflictFeedback(DirectNativeConflictReview Review, bool AwaitingPeer);

public sealed partial class DirectPeerSyncViewModel
{
    private const string NativeMetadataRead = "direct-native-metadata-conflicts";
    private const string NativeAppRecordsRead = "direct-native-app-record-conflicts";
    private const string NativeRatingsRead = "direct-native-rating-conflicts";

    [ObservableProperty] private ImmutableArray<DirectNativeMetadataConflict> nativeMetadataConflicts = [];
    [ObservableProperty] private ImmutableArray<DirectNativeAppRecordConflict> nativeAppRecordConflicts = [];
    [ObservableProperty] private ImmutableArray<DirectNativeRatingConflict> nativeRatingConflicts = [];
    [ObservableProperty] private DirectNativeConflictFeedback? nativeConflictFeedback;

    private DirectPeerCatalogTarget? NativeConflictTarget => SelectedAgreement is { Terms.IsCompleteNativeReplica: true } agreement &&
        SelectableCatalog(agreement.AgreementId) is { } catalog ? new(agreement.AgreementId, catalog) : null;

    /// <summary>Loads native metadata, app record, and rating conflicts for the selected replica.</summary>
    private async Task ReadNativeConflictsAsync(DirectPeerCatalogTarget target, CancellationToken token, bool preserveFailure = false)
    {
        var epoch = Scope;
        var metadata = await ReadAsync(new GetDirectNativeMetadataConflicts(target), NativeMetadataRead, value => NativeMetadataConflicts = value,
            token, _ => NativeConflictTarget == target, preserveFailure);
        var records = await ReadAsync(new GetDirectNativeAppRecordConflicts(target), NativeAppRecordsRead, value => NativeAppRecordConflicts = value,
            token, _ => NativeConflictTarget == target, preserveFailure || !metadata);
        var ratings = await ReadAsync(new GetDirectNativeRatingConflicts(target), NativeRatingsRead, value => NativeRatingConflicts = value,
            token, _ => NativeConflictTarget == target, preserveFailure || !metadata || !records);
        if (metadata && records && ratings)
            await PostAsync(epoch, () =>
            {
                if (NativeConflictTarget == target && SelectedAgreement is { IsRevoked: false } &&
                    NativeConflictFeedback is { AwaitingPeer: true } pending && !IncludesNativeConflict(pending.Review))
                    NativeConflictFeedback = pending with { AwaitingPeer = false };
            });
    }

    private void ClearNativeConflicts()
    {
        DiscardQuery(NativeMetadataRead);
        DiscardQuery(NativeAppRecordsRead);
        DiscardQuery(NativeRatingsRead);
        NativeMetadataConflicts = [];
        NativeAppRecordConflicts = [];
        NativeRatingConflicts = [];
        NativeConflictFeedback = null;
    }

    private bool IncludesNativeConflict(DirectNativeConflictReview review) => review switch
    {
        DirectNativeConflictReview.Metadata metadata => NativeMetadataConflicts.Any(conflict => conflict.Token.ConflictId == metadata.Conflict.Token.ConflictId),
        DirectNativeConflictReview.AppRecords app => NativeAppRecordConflicts.Any(conflict => conflict.Token.Scope == app.Conflict.Token.Scope &&
            conflict.Token.OriginalOperationId == app.Conflict.Token.OriginalOperationId),
        DirectNativeConflictReview.Rating rating => NativeRatingConflicts.Any(conflict => conflict.Token.Scope == rating.Conflict.Token.Scope &&
            conflict.Token.OriginalOperationId == rating.Conflict.Token.OriginalOperationId),
        _ => false
    };

    private bool CanResolveNativeConflict(DirectNativeConflictDecision? decision) => CanWrite && NativeConflictTarget.HasValue &&
        SelectedAgreement is { IsRevoked: false } && decision is { } choice && Enum.IsDefined(choice.Choice) &&
        (NativeConflictFeedback is not { AwaitingPeer: true } pending || !SameNativeReview(pending.Review, choice.Review)) && (choice.Review switch
        {
            DirectNativeConflictReview.Metadata reviewed => reviewed.Conflict.HasActiveConsent &&
                NativeMetadataConflicts.Any(conflict => conflict.Token == reviewed.Conflict.Token && AllowsChoice(conflict.ReviewState, choice.Choice)) &&
                (choice.Choice == DirectNativeMetadataChoice.KeepPeer || reviewed.Conflict.Local is not null),
            DirectNativeConflictReview.AppRecords reviewed => reviewed.Conflict.HasActiveConsent &&
                NativeAppRecordConflicts.Any(conflict => conflict.Token == reviewed.Conflict.Token && AllowsChoice(conflict.ReviewState, choice.Choice)),
            DirectNativeConflictReview.Rating reviewed => reviewed.Conflict.HasActiveConsent &&
                NativeRatingConflicts.Any(conflict => conflict.Token == reviewed.Conflict.Token && AllowsChoice(conflict.ReviewState, choice.Choice)),
            _ => false
        });

    private static bool AllowsChoice(DirectNativeConflictReviewState state, DirectNativeMetadataChoice choice) =>
        state == DirectNativeConflictReviewState.Available ||
        choice == DirectNativeMetadataChoice.KeepPeer && state == DirectNativeConflictReviewState.AuthorCompeting;

    private static bool SameNativeReview(DirectNativeConflictReview first, DirectNativeConflictReview second) => (first, second) switch
    {
        (DirectNativeConflictReview.Metadata left, DirectNativeConflictReview.Metadata right) => left.Conflict.Token == right.Conflict.Token,
        (DirectNativeConflictReview.AppRecords left, DirectNativeConflictReview.AppRecords right) => left.Conflict.Token == right.Conflict.Token,
        (DirectNativeConflictReview.Rating left, DirectNativeConflictReview.Rating right) => left.Conflict.Token == right.Conflict.Token,
        _ => false
    };

    /// <summary>Applies an explicit reviewed variant through the native owning command.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes a completed local apply from a pending peer confirmation.</remarks>
    [RelayCommand(CanExecute = nameof(CanResolveNativeConflict))]
    private Task ResolveNativeConflictAsync(DirectNativeConflictDecision? decision, CancellationToken token)
    {
        if (decision is not { } choice || NativeConflictTarget is not { } target || !CanResolveNativeConflict(choice))
            return Task.CompletedTask;

        var operation = Guid.NewGuid();
        Task Reload() => ReadNativeConflictsAsync(target, CancellationToken.None, preserveFailure: true);
        void Accept(bool awaitingPeer) => NativeConflictFeedback = new(choice.Review, awaitingPeer);
        switch (choice.Review)
        {
            case DirectNativeConflictReview.Metadata metadata when choice.Choice == DirectNativeMetadataChoice.KeepLocal:
                return WriteAsync(new KeepDirectNativeLocalMetadata(target, metadata.Conflict.Token), _ => Accept(true), token,
                    result => NativeConflictTarget == target && result.ConflictId == metadata.Conflict.Token.ConflictId &&
                        result.IncomingOperationId == metadata.Conflict.Token.IncomingOperationId &&
                        result.IncomingPosition == metadata.Conflict.Token.IncomingPosition,
                    blocksInteraction: true, operationId: operation, afterResult: Reload);
            case DirectNativeConflictReview.Metadata metadata:
                return WriteAsync(new KeepDirectNativePeerMetadata(target, metadata.Conflict.Token), _ => Accept(false), token,
                    result => NativeConflictTarget == target && result.LocalResolutionOperation.OperationId == operation &&
                        result.Acknowledgment.Scope == metadata.Conflict.Token.Scope &&
                        result.Acknowledgment.Acknowledgment.Position == metadata.Conflict.Token.IncomingPosition,
                    blocksInteraction: true, operationId: operation, afterResult: Reload);
            case DirectNativeConflictReview.AppRecords app:
                return WriteAsync(new ResolveDirectNativeAppRecordConflict(target, app.Conflict.Token, choice.Choice),
                    result => Accept(result.State == DirectNativeAppRecordResolutionState.AwaitingAuthor), token,
                    result => NativeConflictTarget == target && result.Expected == app.Conflict.Token && result.Choice == choice.Choice &&
                        result.ResolutionOperationId == operation && result.State != DirectNativeAppRecordResolutionState.Competing,
                    blocksInteraction: true, operationId: operation, afterResult: Reload);
            case DirectNativeConflictReview.Rating rating:
                return WriteAsync(new ResolveDirectNativeRatingConflict(target, rating.Conflict.Token, choice.Choice),
                    result => Accept(result.State == DirectNativeRatingResolutionState.AwaitingAuthor), token,
                    result => NativeConflictTarget == target && result.Expected == rating.Conflict.Token && result.Choice == choice.Choice &&
                        result.ResolutionOperationId == operation && result.State is DirectNativeRatingResolutionState.PeerApplied or
                            DirectNativeRatingResolutionState.AwaitingAuthor or DirectNativeRatingResolutionState.AuthorSuperseded,
                    blocksInteraction: true, operationId: operation, afterResult: Reload);
            default:
                return Task.CompletedTask;
        }
    }

    partial void OnNativeMetadataConflictsChanged(ImmutableArray<DirectNativeMetadataConflict> value) =>
        ResolveNativeConflictCommand.NotifyCanExecuteChanged();

    partial void OnNativeAppRecordConflictsChanged(ImmutableArray<DirectNativeAppRecordConflict> value) =>
        ResolveNativeConflictCommand.NotifyCanExecuteChanged();

    partial void OnNativeRatingConflictsChanged(ImmutableArray<DirectNativeRatingConflict> value) =>
        ResolveNativeConflictCommand.NotifyCanExecuteChanged();

    partial void OnNativeConflictFeedbackChanged(DirectNativeConflictFeedback? value) => ResolveNativeConflictCommand.NotifyCanExecuteChanged();
}
