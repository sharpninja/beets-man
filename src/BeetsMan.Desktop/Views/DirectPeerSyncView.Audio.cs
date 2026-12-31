using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;

namespace BeetsMan.Desktop.Views;

internal sealed partial class DirectPeerSyncView
{
    private readonly StackPanel audioArea = new StackPanel().WithSpacing(gap: 8);
    private readonly StackPanel audioTransfers = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 6);
    private readonly TextBlock audioTrack = Text();
    private readonly TextBlock audioDestination = Text();
    private readonly TextBlock audioVersion = Text();
    private readonly Dictionary<(Guid Agreement, Guid Track), string> trackTitles = [];
    private Border audioCard = null!;
    private Button submitAudio = null!;
    private (DirectPeerCatalogTarget Catalog, Guid Track)? requestedAudio;
    private ImmutableArray<DirectPeerAudioAdmission> renderedTransfers = [];

    /// <summary>Reports whether the selected shared-library track has an authorized missing-audio action.</summary>
    /// <remarks>2026-11-30: Tie FR-PEERSYNC-001#ac-missing-audio to the current catalog and exclude locally available tracks.</remarks>
    internal bool CanReviewMissingAudio(CatalogRow row) => row.Availability == TrackAvailability.Unavailable && row.Id != Guid.Empty &&
        !model.IsWriting && model.SelectedCatalog is { } target && model.State is { LocalIdentity: { } local } state &&
        state.Agreements.FirstOrDefault(item => item.AgreementId == target.AgreementId && item.LocalCatalogId == target.LocalCatalogId) is
            { IsRevoked: false, BaselinePeerConfirmed: true, SyncStage: DirectPeerSyncStage.Incremental } agreement &&
        state.Proposals.FirstOrDefault(item => item.ProposalId == agreement.AgreementId) is { } proposal &&
        AllowsIncomingAudio(agreement, proposal.Initiator.InstanceId == local.InstanceId) &&
        !state.Transfers.Any(item => item.AgreementId == target.AgreementId && item.TrackId == row.Id &&
            item.Status is DirectPeerAudioStatus.Queued or DirectPeerAudioStatus.Staging or DirectPeerAudioStatus.Publishing);

    /// <summary>Opens review for a single missing track from the visible Library selection.</summary>
    /// <remarks>2026-11-30: Keep the initial click read-only for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    internal Task ReviewMissingAudioAsync(CatalogRow row) => DesktopFaults.ObserveBackgroundAsync(() => OpenAudioAsync(row), logger, CancellationToken.None);

    private async Task OpenAudioAsync(CatalogRow row)
    {
        var route = new WorkspaceRoute(Workspace.Sync);
        if (!CanReviewMissingAudio(row) || model.SelectedCatalog is not { } target ||
            !shell.NavigateCommand.CanExecute(route) || !model.SelectAgreementCommand.CanExecute(target.AgreementId))
            return;
        model.SelectAgreementCommand.Execute(target.AgreementId);
        await shell.NavigateCommand.ExecuteAsync(route);
        if (shell.State?.Route != route || model.SelectedCatalog != target || model.SelectedAgreementId != target.AgreementId)
            return;
        requestedAudio = (target, row.Id);
        trackTitles[(target.AgreementId, row.Id)] = row.Title;
        await model.ReviewAudioTrackCommand.ExecuteAsync(row.Id);
        ProjectAudio(model.SelectedAgreement);
        if (audioCard.IsVisible)
            audioCard.BringIntoView();
    }

    /// <summary>Builds the exact audio review and the retained status for this agreement’s transfers.</summary>
    /// <remarks>2026-11-30: Keep admitted, verified, reused and failed requests distinguishable for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    private Control BuildAudio()
    {
        submitAudio = Action("Request audio", "RequestAudio", model.RequestAudioCommand);
        var cancel = Action("Cancel", "CloseAudioReview");
        cancel.Click += (_, _) => { requestedAudio = null; ProjectAudio(model.SelectedAgreement); };
        Identity(audioTrack, "Audio.Track");
        Identity(audioDestination, "Audio.Destination");
        Identity(audioVersion, "Audio.Version");
        var actions = new WrapPanel().WithSpacing(itemGap: 8, lineGap: 6);
        actions.Children.AddRange([submitAudio, cancel]);
        audioCard = WorkspaceChrome.Card(new StackPanel { Children = { Heading("Review missing audio"), audioTrack,
            Text("Approved receiving folder"), audioDestination, audioVersion, actions } }.WithSpacing(gap: 6)).WithSpacing(padding: new Thickness(12));
        audioArea.Children.AddRange([Heading("Audio transfers"), audioCard, audioTransfers]);
        return audioArea;
    }

    private void ProjectAudio(DirectPeerAgreementProjection? agreement)
    {
        var review = model.AudioReview;
        var matching = requestedAudio is { } request && review is not null && agreement?.AgreementId == request.Catalog.AgreementId &&
            agreement.LocalCatalogId == request.Catalog.LocalCatalogId && review.AgreementId == request.Catalog.AgreementId && review.TrackId == request.Track;
        var target = matching ? model.ReceivingRoots.FirstOrDefault(root => root.Id == review!.ReceivingRootId) : null;
        audioCard.IsVisible = matching;
        audioTrack.Text = matching ? trackTitles.GetValueOrDefault((review!.AgreementId, review.TrackId)) : null;
        audioDestination.Text = target?.AbsolutePath ?? "Receiving folder unavailable";
        audioVersion.Text = matching ? $"Reviewed media version {review!.MediaVersion.OperationId:D}" : null;
        submitAudio.IsEnabled = matching && target is not null && model.RequestAudioCommand.CanExecute(null);
        var transfers = ReadTransfers(agreement?.AgreementId);
        audioArea.IsVisible = matching || !transfers.IsEmpty;
        if (!renderedTransfers.SequenceEqual(transfers))
        {
            renderedTransfers = transfers;
            audioTransfers.Children.Clear();
            foreach (var item in transfers)
                audioTransfers.Children.Add(BuildTransfer(item));
        }
    }

    private ImmutableArray<DirectPeerAudioAdmission> ReadTransfers(Guid? agreement)
    {
        if (agreement is null)
            return [];
        ImmutableArray<DirectPeerAudioAdmission> transfers = [.. (model.State?.Transfers ?? []).Where(item => item.AgreementId == agreement)];
        return model.LastAudioAdmission is { } admitted && admitted.AgreementId == agreement &&
            !transfers.Any(item => item.TransferId == admitted.TransferId) ? transfers.Insert(0, admitted) : transfers;
    }

    /// <summary>Renders one transfer status in the alternating list.</summary>
    /// <remarks>2026-12-29: Let the transfer list provide the card surface for TR-DESKTOPSTYLE-ARCH-001#ac-theme-row-surfaces.</remarks>
    private Control BuildTransfer(DirectPeerAudioAdmission item)
    {
        var status = Text(item.Status switch
        {
            DirectPeerAudioStatus.Queued => "Queued · waits for the other desktop",
            DirectPeerAudioStatus.Staging => $"Receiving · {item.VerifiedBytes:N0} bytes verified",
            DirectPeerAudioStatus.Publishing => "Publishing verified audio",
            DirectPeerAudioStatus.Available => "Available · verified audio received",
            DirectPeerAudioStatus.Existing => "Available · existing audio verified",
            DirectPeerAudioStatus.DestinationConflict => "Destination conflict · the existing file was kept",
            DirectPeerAudioStatus.Cancelled => "Cancelled",
            _ => "Transfer failed"
        });
        Identity(status, $"Transfer.{item.TransferId ?? item.TrackId:N}.Status");
        var label = Text(trackTitles.GetValueOrDefault((item.AgreementId, item.TrackId), $"Track {item.TrackId:D}"));
        var card = new StackPanel { Children = { label, status } }.WithSpacing(gap: 4);
        if (item.Status is DirectPeerAudioStatus.Staging or DirectPeerAudioStatus.Publishing)
            card.Children.Add(new ProgressBar { Maximum = Math.Max(1, item.TotalBytes ?? 0), Value = item.VerifiedBytes,
                IsIndeterminate = item.TotalBytes is null });
        return WorkspaceChrome.Card(card, inheritRowSurface: true).WithSpacing(padding: new Thickness(12));
    }
}
