using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PresentationState;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Captures an explicit pairing proposal and its expected media revision.</summary>
public sealed record PairPeerInput(Guid PeerId, ShareSelection Share, long Revision);

/// <summary>Owns device pairing, PC mirror controls and transfer recovery.</summary>
/// <remarks>2026-11-24: Bind FR-FILESYNC-001#ac-mirror, ac-arrival and ac-safety without blocking navigation.</remarks>
/// <remarks>2026-11-25: Load the scoped export for the selected Android peer for FR-FILESYNC-001#ac-arrival and ac-playlist-drop.</remarks>
/// <remarks>2026-11-25: Follow the selected publication by transfer ID through FR-FILESYNC-001#ac-safety.</remarks>
/// <remarks>2026-11-26: Review and retry the displayed checkpoint for FR-FILESYNC-001#ac-safety and FR-DISPATCH-001#ac-wait-pointer.</remarks>
public sealed partial class MediaSyncViewModel(PresentationServices services, Guid ownerId, ShellViewModel shell,
    DeviceExportViewModel? deviceExport = null)
    : PresentationViewModel(services, ownerId)
{
    [ObservableProperty] private MediaSyncState? state;
    [ObservableProperty] private Guid? selectedPeerId;
    [ObservableProperty] private MediaTransferState? transfer;
    [ObservableProperty] private bool isTransferErrorOpen;
    [ObservableProperty] private bool directoryDeviceUnavailable;
    [ObservableProperty] private MediaPairingCandidate? pairingCandidate;
    [ObservableProperty] private (Guid PeerId, long Revision)? pairingReceipt;

    private GetMediaTransfer? trackedTransfer;
    private CancellationTokenSource? transferLifetime;
    private ResumeMediaTransfer? retryIntent;
    private Guid retryOperation;
    private volatile bool directoryVisible;
    private long directoryGeneration;
    private GetMediaPairingCandidate? pairingQuery;
    private MediaPairingCandidate? attemptedPairing;

    [RelayCommand]
    private Task LoadAsync(Guid? routePeerId, CancellationToken token) => LoadPeerAsync(routePeerId, token);

    /// <summary>Confirms the scoped query and optional device projection for the current selection.</summary>
    /// <remarks>2026-11-26: Acknowledge only applied projections for FR-FILESYNC-001#ac-arrival.</remarks>
    /// <remarks>2026-11-26: A deliberate edit of a cached Android list does not require a live device for FR-FILESYNC-001#ac-playlist-drop.</remarks>
    private async Task<bool> LoadPeerAsync(Guid? routePeerId, CancellationToken token, Func<MediaPeer?, bool>? acceptsPeer = null,
        Func<bool>? isCurrentRoute = null)
    {
        var loadDevice = Task.FromResult(false);
        var applied = await ReadAsync(new GetMediaSyncState(), "media", result =>
        {
            State = result;
            var peer = routePeerId ?? SelectedPeerId;
            var selected = result.Peers.FirstOrDefault(item => item.PeerId == peer);
            if (acceptsPeer?.Invoke(selected) != false)
                loadDevice = SelectAsync(selected, token);
        }, token, result => Accepts(result) && (isCurrentRoute?.Invoke() ?? true)).ConfigureAwait(false);
        return applied && await loadDevice.ConfigureAwait(false);
    }

    /// <summary>Loads the usual media projection for the peer selected by the shell's accepted arrival.</summary>
    /// <remarks>2026-11-24: Bind the STB21 destination query for FR-FILESYNC-001#ac-arrival.</remarks>
    /// <remarks>2026-11-26: Retry an incomplete projection and respect a newer route for FR-FILESYNC-001#ac-arrival.</remarks>
    internal async Task<bool> LoadArrivedPeerAsync(ShellViewModel shell, Guid peer, CancellationToken token)
    {
        var read = Task.FromResult(false);
        await PostAsync(Scope, () =>
        {
            if (shell.IsActive)
                read = IsArrivalRoute()
                    ? LoadPeerAsync(peer, token, candidate => candidate is { Kind: MediaPeerKind.Android, Connected: true }, IsArrivalRoute)
                    : Task.FromResult(true);
        }).ConfigureAwait(false);
        return await read.ConfigureAwait(false);

        bool IsArrivalRoute() => shell.IsActive && shell.State?.Route is { Workspace: Workspace.Sync, PeerId: var selected } && selected == peer;
    }

    /// <summary>Loads the directory without changing the selected Android device or export plan.</summary>
    /// <remarks>2026-11-26: Keep STB10 mirror navigation independent of the FR-FILESYNC-001#ac-playlist-drop selection.</remarks>
    [RelayCommand]
    private Task OpenMirrorsAsync(CancellationToken token) => ReadDirectoryAsync(token, background: false);

    /// <summary>Tracks the directory's visual lifetime independently from the Android Sync pane.</summary>
    /// <remarks>2026-11-26: Reject late directory progress after navigation for FR-DISPATCH-001#ac-update.</remarks>
    internal void SetDirectoryVisible(bool visible)
    {
        if (directoryVisible == visible)
            return;
        directoryGeneration++;
        directoryVisible = visible;
        DirectoryDeviceUnavailable = false;
    }

    /// <summary>Reads current mirror progress without blocking interactions or erasing foreground feedback.</summary>
    /// <remarks>2026-11-26: Bind observed STB10 progress for FR-FILESYNC-001#ac-mirror.</remarks>
    internal async Task RefreshDirectoryAsync(CancellationToken token)
    {
        if (!directoryVisible)
            return;
        var read = Task.CompletedTask;
        await PostAsync(Scope, () =>
        {
            if (directoryVisible && !IsWriting && !OpenMirrorsCommand.IsRunning &&
                !OpenDirectoryDeviceCommand.IsRunning && !SelectDirectoryAndroidCommand.IsRunning)
                read = ReadDirectoryAsync(token, background: true);
        }).ConfigureAwait(false);
        await read.ConfigureAwait(false);
    }

    /// <summary>Accepts a directory snapshot only while its requesting view is current.</summary>
    /// <remarks>2026-11-26: Keep native progress readback scoped to visible mirrors for FR-FILESYNC-001#ac-mirror.</remarks>
    private Task ReadDirectoryAsync(CancellationToken token, bool background)
    {
        var generation = directoryGeneration;
        return ReadAsync(new GetMediaSyncState(), "media-directory", incoming => State = incoming, token,
            incoming => directoryGeneration == generation && !IsWriting && Accepts(incoming), preserveFailure: background);
    }

    /// <summary>Opens the selected Android list after its own plan and layout have been confirmed.</summary>
    /// <remarks>2026-11-26: Bind SCR48.C03 for FR-FILESYNC-001#ac-playlist-drop without routing after the operator leaves Sync.</remarks>
    [RelayCommand]
    private Task OpenDirectoryDeviceAsync(Guid peerId, CancellationToken token) => LoadDirectoryDeviceAsync(peerId, openList: true, token);

    /// <summary>Projects the selected Android device in the directory without opening the compact Sync list.</summary>
    /// <remarks>2026-11-26: Share the existing scoped device and layout reads for FR-FILESYNC-001#ac-layouts.</remarks>
    [RelayCommand]
    private Task SelectDirectoryAndroidAsync(Guid peerId, CancellationToken token) => LoadDirectoryDeviceAsync(peerId, openList: false, token);

    /// <summary>Loads exactly one registered Android peer while the requesting directory is current.</summary>
    /// <remarks>2026-11-26: Reuse selection from SCR48 and SCR50 for FR-FILESYNC-001#ac-layouts and ac-playlist-drop.</remarks>
    private async Task LoadDirectoryDeviceAsync(Guid peerId, bool openList, CancellationToken token)
    {
        var generation = directoryGeneration;
        if (!IsDirectoryCurrent() || !CanWrite || State?.Peers.Any(peer => peer.PeerId == peerId && peer.Kind == MediaPeerKind.Android) != true)
            return;
        DirectoryDeviceUnavailable = false;
        var scope = Scope;
        var loaded = await LoadPeerAsync(peerId, token, peer => peer is { Kind: MediaPeerKind.Android }, IsDirectoryCurrent).ConfigureAwait(false);
        var navigation = Task.CompletedTask;
        await PostAsync(scope, () =>
        {
            if (!IsDirectoryCurrent() || token.IsCancellationRequested)
                return;
            if (!loaded || SelectedPeerId != peerId)
                DirectoryDeviceUnavailable = true;
            else if (openList)
            {
                var destination = new WorkspaceRoute(Workspace.Sync, peerId);
                if (shell.NavigateCommand.CanExecute(destination))
                    navigation = shell.NavigateCommand.ExecuteAsync(destination);
            }
        }).ConfigureAwait(false);
        await navigation.ConfigureAwait(false);

        bool IsDirectoryCurrent() => directoryVisible && directoryGeneration == generation && shell.IsActive &&
            shell.State?.Route is { Workspace: Workspace.Sync, PeerId: null };
    }

    [RelayCommand]
    private Task BeginPairingAsync(CancellationToken token) => shell.OpenOverlayAsync(Scope.OwnerId, new OverlayIntent.PairMediaPeer(), token);

    /// <summary>Gets the topmost pairing overlay owned by this media presentation.</summary>
    /// <remarks>2026-11-26: Tie SCR51 results to one dialog for FR-DISPATCH-001#ac-update.</remarks>
    internal Guid? ActivePairingOverlay => shell.State is { Overlays.IsDefaultOrEmpty: false } current &&
        current.Overlays[^1] is { Intent: OverlayIntent.PairMediaPeer, OwnerId: var owner } overlay && owner == Scope.OwnerId
        ? overlay.OverlayId : null;

    /// <summary>Retires the candidate and any in-flight lookup when SCR51 closes.</summary>
    /// <remarks>2026-11-26: Keep late review data out of a subsequent dialog for FR-DISPATCH-001#ac-update.</remarks>
    internal void ResetPairingReview()
    {
        pairingQuery = null;
        attemptedPairing = null;
        LookupPairingCommand.Cancel();
        PairingCandidate = null;
        ClearFailure();
    }

    /// <summary>Checks the current native ID and share type while keeping the dialog editable.</summary>
    /// <remarks>2026-11-26: Resolve only the current form values for FR-FILESYNC-001#ac-layouts and FR-DISPATCH-001#ac-update.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task LookupPairingAsync(GetMediaPairingCandidate query, CancellationToken token)
    {
        if (ActivePairingOverlay is not { } overlay || IsWriting)
            return;
        pairingQuery = query;
        attemptedPairing = null;
        PairingCandidate = null;
        ClearFailure();
        if (string.IsNullOrWhiteSpace(query.SyncthingDeviceId))
            return;

        var scope = Scope;
        try { await Task.Delay(TimeSpan.FromMilliseconds(200), token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        var read = Task.CompletedTask;
        await PostAsync(scope, () =>
        {
            if (ActivePairingOverlay == overlay && pairingQuery == query && !token.IsCancellationRequested)
                read = ReadPairingReviewAsync(query, overlay, token, preserveFailure: false);
        }).ConfigureAwait(false);
        await read.ConfigureAwait(false);
    }

    /// <summary>Accepts only results for the current review and the currently open pairing overlay.</summary>
    /// <remarks>2026-11-26: Match the native ID and share kind for FR-FILESYNC-001#ac-safety.</remarks>
    private Task ReadPairingReviewAsync(GetMediaPairingCandidate query, Guid overlay, CancellationToken token, bool preserveFailure) =>
        ReadAsync(query, "media-pairing-review", candidate => PairingCandidate = candidate, token,
            candidate => ActivePairingOverlay == overlay && pairingQuery == query && !token.IsCancellationRequested &&
                candidate.SyncthingDeviceId == query.SyncthingDeviceId.Trim() && candidate.Share.Kind == query.Kind, preserveFailure: preserveFailure);

    /// <summary>Approves the currently displayed destination and offers it through the original pairing command.</summary>
    /// <remarks>2026-11-26: Require an explicit SCR51 approval and retain the original operation on retry for FR-FILESYNC-001#ac-safety.</remarks>
    [RelayCommand]
    private Task ApprovePairingAsync(CancellationToken token)
    {
        if (!CanWrite || ActivePairingOverlay is not { } overlay || PairingCandidate is not { } candidate)
            return Task.CompletedTask;
        if (attemptedPairing == candidate && Failure?.Retry is { } retry)
            return retry(token);
        attemptedPairing = candidate;
        return OfferPairingAsync(new(candidate.PeerId, candidate.Share, candidate.Revision), token, candidate.SyncthingDeviceId, overlay);
    }

    [RelayCommand]
    private Task ShareFilesAsync(PairPeerInput input, CancellationToken token) => OfferPairingAsync(input, token);

    /// <summary>Projects the verified offer and closes only the matching dialog after acknowledgment.</summary>
    /// <remarks>2026-11-26: Keep the SCR51 dialog open and blocked until the host settles for FR-DISPATCH-001#ac-wait-pointer.</remarks>
    /// <remarks>2026-11-26: Close on an exact acknowledgment while retaining newer observed progress for FR-DISPATCH-001#ac-update.</remarks>
    private async Task OfferPairingAsync(PairPeerInput input, CancellationToken token, string? nativeId = null, Guid? overlay = null)
    {
        var loadDevice = Task.CompletedTask;
        var acknowledged = false;
        await WriteAsync(new PairMediaPeer(input.PeerId, input.Share, input.Revision) { ExpectedSyncthingDeviceId = nativeId }, incoming =>
        {
            var observed = State;
            if (overlay is null || observed is null || incoming.Revision > observed.Revision)
            {
                State = incoming;
                observed = incoming;
            }
            if (overlay is not null)
                PairingReceipt = (input.PeerId, observed.Revision);
            acknowledged = true;
            if (overlay is null)
                loadDevice = SelectAsync(incoming.Peers.FirstOrDefault(peer => peer.PeerId == input.PeerId), token);
        }, token, incoming => overlay is null ? Accepts(incoming) : ActivePairingOverlay == overlay &&
            incoming.Peers.Any(peer => peer.PeerId == input.PeerId && peer.Kind == input.Share.Kind) &&
            incoming.Shares.Count(share => share.PeerId == input.PeerId) == 1,
            blocksInteraction: overlay is not null, afterResult: AfterResult).ConfigureAwait(false);
        await loadDevice.ConfigureAwait(false);

        Task AfterResult()
        {
            if (overlay is not { } current || ActivePairingOverlay != current)
                return Task.CompletedTask;
            if (acknowledged)
                return shell.CloseAsync(current, OverlayCloseReason.Close, CancellationToken.None);
            if (Failure?.Kind != PresentationFailureKind.Conflict || pairingQuery is not { } query)
                return Task.CompletedTask;
            PairingCandidate = null;
            attemptedPairing = null;
            return ReadPairingReviewAsync(query, current, token, preserveFailure: true);
        }
    }

    /// <summary>Uses the accepted directory entry to scope Android export state.</summary>
    /// <remarks>2026-11-26: Include Android device readiness in FR-FILESYNC-001#ac-arrival acknowledgment.</remarks>
    private Task<bool> SelectAsync(MediaPeer? peer, CancellationToken token)
    {
        SelectedPeerId = peer?.PeerId;
        return deviceExport?.SelectDeviceAsync(peer is { Kind: MediaPeerKind.Android } ? peer.PeerId : null, token) ?? Task.FromResult(true);
    }

    /// <summary>Returns the tracked publication only for the Android device that owns its registered share.</summary>
    /// <remarks>2026-11-26: Keep a transfer observable while changing panels without mixing devices in FR-FILESYNC-001#ac-safety.</remarks>
    /// <remarks>2026-11-26: Verify the same scoped projection through TEST-FILESYNC-002 at the real HTTPS boundary.</remarks>
    public MediaTransferState? TransferForDevice(Guid? peerId) =>
        peerId is { } id && Transfer is { } current &&
        State?.Shares.Any(share => share.PeerId == id && share.ShareId == current.ShareId) == true ? current : null;

    /// <summary>Requests a host scan for the exact selected PC mirror share.</summary>
    /// <remarks>2026-11-26: Keep existing progress while SCR48.C02 awaits its result for FR-FILESYNC-001#ac-mirror and FR-DISPATCH-001#ac-wait-pointer.</remarks>
    [RelayCommand]
    private Task RescanAsync(Guid shareId, CancellationToken token) => State is { } current &&
        current.Shares.Any(share => share.ShareId == shareId && current.Peers.Any(peer => peer.PeerId == share.PeerId && peer.Kind == MediaPeerKind.PcMirror))
            ? WriteAsync(new RescanMediaShare(shareId), incoming => State = incoming, token, Accepts, blocksInteraction: true)
            : Task.CompletedTask;

    [RelayCommand]
    private Task PauseMirrorAsync(MediaShare share, CancellationToken token) => SetMirrorAsync(share, true, token);

    [RelayCommand]
    private Task ResumeMirrorAsync(MediaShare share, CancellationToken token) => SetMirrorAsync(share, false, token);

    [RelayCommand]
    private Task InspectTransferAsync(Guid transferId, CancellationToken token)
    {
        if (!IsActive || transferId == Guid.Empty)
            return Task.CompletedTask;
        TrackTransfer(transferId);
        return ReadTransferAsync(trackedTransfer!, transferLifetime!.Token, token, background: false);
    }

    /// <summary>Shows the failure from the currently selected, observed transfer checkpoint.</summary>
    /// <remarks>2026-11-26: Keep SCR55 tied to its publication for FR-FILESYNC-001#ac-safety.</remarks>
    [RelayCommand]
    private void OpenTransferError(Guid transferId)
    {
        if (IsActive && trackedTransfer?.TransferId == transferId && Transfer is { FailureCode: not null })
        {
            ClearFailure();
            IsTransferErrorOpen = true;
        }
    }

    /// <summary>Dismisses the checkpoint without sending a retry.</summary>
    /// <remarks>2026-11-26: Preserve the outstanding transfer for SCR55.C02 and FR-FILESYNC-001#ac-safety.</remarks>
    [RelayCommand]
    private void CloseTransferError()
    {
        if (!RetryTransferCommand.IsRunning && !IsInteractionBlocked)
            IsTransferErrorOpen = false;
    }

    /// <summary>Follows the newly selected transfer without carrying progress or retry state over from the prior selection.</summary>
    /// <remarks>2026-11-25: Reset the selected transfer when a different publication is tracked for FR-FILESYNC-001#ac-safety.</remarks>
    internal void TrackTransfer(Guid? transferId)
    {
        if (transferId == Guid.Empty || trackedTransfer?.TransferId == transferId)
            return;
        ReleaseTransferRead();
        transferLifetime = transferId is null ? null : new CancellationTokenSource();
        Volatile.Write(ref trackedTransfer, transferId is { } id ? new(id) : null);
        retryIntent = null;
        IsTransferErrorOpen = false;
        Transfer = null;
    }

    /// <summary>Refreshes the current nonterminal transfer without blocking the workspace or replacing foreground feedback.</summary>
    /// <remarks>2026-11-25: Read current progress through CQRS for FR-FILESYNC-001#ac-safety.</remarks>
    internal async Task RefreshTransferAsync(CancellationToken token)
    {
        if (Volatile.Read(ref trackedTransfer) is null || Transfer?.Phase is TransferPhase.Complete or TransferPhase.Failed)
            return;
        var read = Task.CompletedTask;
        await PostAsync(Scope, () =>
        {
            if (!token.IsCancellationRequested && trackedTransfer is { } request &&
                Transfer?.Phase is not (TransferPhase.Complete or TransferPhase.Failed) &&
                !InspectTransferCommand.IsRunning && !RetryTransferCommand.IsRunning)
                read = ReadTransferAsync(request, transferLifetime!.Token, token, background: true);
        }).ConfigureAwait(false);
        await read.ConfigureAwait(false);
    }

    /// <summary>Applies only a current result for the selected transfer and preserves feedback during background reads.</summary>
    private async Task ReadTransferAsync(GetMediaTransfer request, CancellationToken selection, CancellationToken token, bool background)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(selection, token);
        await ReadAsync(request, background ? "transfer-refresh" : "transfer", incoming => Transfer = incoming, linked.Token,
            incoming => ReferenceEquals(trackedTransfer, request) && AcceptsTransfer(incoming), preserveFailure: background).ConfigureAwait(false);
    }

    /// <summary>Cancels outstanding status reads when the selected transfer or workspace is retired.</summary>
    private void ReleaseTransferRead()
    {
        transferLifetime?.Cancel();
        transferLifetime?.Dispose();
        transferLifetime = null;
    }

    protected override void OnDisposed() => ReleaseTransferRead();

    /// <summary>Resumes the selected transfer with the displayed revision and a stable retry identity.</summary>
    /// <remarks>2026-11-26: Keep SCR55 open until acknowledgment for FR-FILESYNC-001#ac-safety and FR-DISPATCH-001#ac-wait-pointer.</remarks>
    [RelayCommand(CanExecute = nameof(CanRetry))]
    private Task RetryTransferAsync(CancellationToken token)
    {
        if (!CanRetry() || Transfer is not { } current)
            return Task.CompletedTask;
        var selection = trackedTransfer;
        var command = new ResumeMediaTransfer(current.TransferId, current.Revision);
        // Keep the operation identity when the host commits but the acknowledgement fails to arrive.
        if (retryIntent != command)
        {
            retryIntent = command;
            retryOperation = Guid.NewGuid();
        }
        var reviewing = IsTransferErrorOpen;
        return WriteAsync(command, incoming =>
        {
            if (AcceptsTransfer(incoming))
                Transfer = incoming;
        }, token, incoming => ReferenceEquals(trackedTransfer, selection) &&
            incoming.TransferId == command.TransferId && incoming.ShareId == current.ShareId && incoming.Revision > command.ExpectedRevision,
            blocksInteraction: reviewing, operationId: retryOperation, afterResult: AfterResult);

        Task AfterResult()
        {
            if (!reviewing || !ReferenceEquals(trackedTransfer, selection) || !IsTransferErrorOpen)
                return Task.CompletedTask;
            if (Transfer is { FailureCode: null })
                IsTransferErrorOpen = false;
            if (Failure?.Kind == PresentationFailureKind.Conflict && selection is not null)
                return ReadTransferAsync(selection, transferLifetime!.Token, token, background: true);
            return Task.CompletedTask;
        }
    }

    /// <summary>Applies background progress only for the selected transfer.</summary>
    public Task ReceiveTransferAsync(MediaTransferState incoming) => PostAsync(Scope, () =>
    {
        if (AcceptsTransfer(incoming))
            Transfer = incoming;
    });

    protected override void OnWriteAvailabilityChanged() => RetryTransferCommand.NotifyCanExecuteChanged();
    /// <summary>Retires a recovered checkpoint outside an outstanding retry.</summary>
    /// <remarks>2026-11-26: Keep the dialog synchronized with the receiver for FR-FILESYNC-001#ac-safety.</remarks>
    partial void OnTransferChanged(MediaTransferState? value)
    {
        if (!IsInteractionBlocked && value is { FailureCode: null })
            IsTransferErrorOpen = false;
        RetryTransferCommand.NotifyCanExecuteChanged();
    }

    private bool CanRetry() => CanWrite && Transfer?.Retryable == true;
    private bool Accepts(MediaSyncState incoming) => incoming.Revision >= (State?.Revision ?? 0);
    private bool AcceptsTransfer(MediaTransferState incoming) => incoming.TransferId == trackedTransfer?.TransferId &&
        incoming.Revision >= (Transfer?.Revision ?? 0);

    /// <summary>Waits for acknowledged mirror state on the exact share and expected revision.</summary>
    /// <remarks>2026-11-26: Block only mirror actions while changing a mirror for FR-FILESYNC-001#ac-mirror and FR-DISPATCH-001#ac-wait-pointer.</remarks>
    private Task SetMirrorAsync(MediaShare share, bool paused, CancellationToken token) => State is { } current &&
        current.Shares.Contains(share) && current.Peers.Any(peer => peer.PeerId == share.PeerId && peer.Kind == MediaPeerKind.PcMirror)
            ? WriteAsync(new SetMirrorPaused(share.ShareId, paused, share.Revision), incoming => State = incoming, token, Accepts, blocksInteraction: true)
            : Task.CompletedTask;
}
