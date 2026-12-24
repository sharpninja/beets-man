using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Represents the user's explicit approval or refusal of the displayed proposal.</summary>
/// <remarks>2026-11-30: Capture the compared fingerprint for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerProposalChoice(bool Approve, string? ConfirmedFingerprint = null);

/// <summary>Captures the reviewed conflict and selected resolution together.</summary>
/// <remarks>2026-11-30: Submit exact competing editions for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerConflictChoice(DirectPeerConflict Reviewed, DirectPeerResolution Resolution);

/// <summary>Owns the direct desktop Sync workspace and its Toolkit-generated commands.</summary>
/// <remarks>2026-11-30: Preserve reviewed identities, choices, versions and progress for FR-PEERSYNC-001 and FR-DISPATCH-001#ac-responsive.</remarks>
public sealed partial class DirectPeerSyncViewModel(PresentationServices services, Guid owner, Guid primaryCatalog, Func<Guid?>? nativeSourceCatalog = null)
    : PresentationViewModel(services, owner)
{
    private const string WorkspaceRead = "direct-peer-workspace";
    private const string RootRead = "direct-peer-roots";
    private const string ConflictRead = "direct-peer-conflicts";
    private const string AudioRead = "direct-peer-audio-track";
    private long workspaceFence;
    private long rootFence;

    [ObservableProperty] private DirectPeerState? state;
    [ObservableProperty] private DirectPeerProposalReview? reviewedProposal;
    [ObservableProperty] private DirectPeerProposalDecision? lastDecision;
    [ObservableProperty] private Guid? selectedAgreementId;
    [ObservableProperty] private DirectPeerCatalogTarget? selectedCatalog;
    [ObservableProperty] private ImmutableArray<DirectPeerReceivingRoot> receivingRoots = [];
    [ObservableProperty] private DirectPeerReceivingRoot? approvedRoot;
    [ObservableProperty] private DirectPeerSyncAdmission? lastSyncAdmission;
    [ObservableProperty] private DirectPeerConflictPage? conflicts;
    [ObservableProperty] private DirectPeerResolutionReceipt? lastResolution;
    [ObservableProperty] private DirectPeerAudioTrackReview? audioReview;
    [ObservableProperty] private DirectPeerAudioAdmission? lastAudioAdmission;
    [ObservableProperty] private DirectPeerRevocationReceipt? lastRevocation;
    [ObservableProperty] private Guid? nativeSourceCatalogId;

    /// <summary>Gets the current projection for the agreement selected in Sync.</summary>
    public DirectPeerAgreementProjection? SelectedAgreement => SelectedAgreementId is { } id ? Agreement(id) : null;

    /// <summary>Identifies the currently admitted writable native owner for the selected Library catalog.</summary>
    internal bool HasWritableNativeCatalog(DirectPeerCatalogTarget target) => SelectableCatalog(target.AgreementId) == target.LocalCatalogId &&
        Agreement(target.AgreementId) is { IsRevoked: false, Terms.IsCompleteNativeReplica: true };

    /// <summary>Gets the desktop library that can supply a baseline or receive one when empty.</summary>
    /// <remarks>2026-11-30: Show the exact library in the direct Sync storage review for FR-PEERSYNC-001#ac-library-baseline.</remarks>
    internal Guid PrimaryCatalogId => primaryCatalog;

    /// <summary>Refreshes directory data without replacing the user's reviewed proposal.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RefreshAsync(CancellationToken token) => RefreshCoreAsync(token, preserveFailure: false);

    /// <summary>Refreshes progress without dismissing feedback from a foreground action.</summary>
    /// <remarks>2026-11-30: Allow live progress updates for FR-PEERSYNC-001#ac-discovery and ac-missing-audio.</remarks>
    internal Task RefreshInBackgroundAsync(CancellationToken token) => RefreshCoreAsync(token, preserveFailure: true);

    private Task RefreshCoreAsync(CancellationToken token, bool preserveFailure)
    {
        var observedRoots = rootFence;
        return Task.WhenAll(
            PostAsync(Scope, () => NativeSourceCatalogId = nativeSourceCatalog?.Invoke()),
            ReadWorkspaceAsync(token, preserveFailure),
            ReadAsync(new GetDirectPeerReceivingRoots(), RootRead, roots => ReceivingRoots = roots, token, _ => observedRoots == rootFence, preserveFailure),
            NativeConflictTarget is { } target
                ? ReadNativeConflictsAsync(target, token, preserveFailure: true) : Task.CompletedTask);
    }

    /// <summary>Refreshes the peer snapshot within the current workspace revision.</summary>
    /// <remarks>2026-11-30: Read local identity after discovery activation for FR-PEERSYNC-001#ac-discovery.</remarks>
    private Task ReadWorkspaceAsync(CancellationToken token, bool preserveFailure)
    {
        var observed = workspaceFence;
        return ReadAsync(new GetDirectPeerState(), WorkspaceRead, snapshot => State = snapshot, token, _ => observed == workspaceFence, preserveFailure);
    }

    /// <summary>Applies discovery preference and reads the first local identity after activation.</summary>
    /// <remarks>2026-11-30: Enable initial pairing without waiting for a polling cycle for FR-PEERSYNC-001#ac-discovery.</remarks>
    [RelayCommand(CanExecute = nameof(CanSetDiscovery))]
    private Task SetDiscoveryAsync(bool enabled, CancellationToken token) => State is { Discovery: var saved } && CanSetDiscovery(enabled)
        ? WriteAsync(new SetPeerDiscoveryEnabled(enabled, saved.PreferenceRevision), result => UpdateWorkspace(current => current with { Discovery = result }),
            token, result => result.Enabled == enabled && result.PreferenceRevision >= saved.PreferenceRevision, blocksInteraction: true,
            afterResult: () => enabled && State is { Discovery.IsRunning: true, LocalIdentity: null }
                ? ReadWorkspaceAsync(CancellationToken.None, preserveFailure: true) : Task.CompletedTask)
        : Task.CompletedTask;

    private bool CanSetDiscovery(bool enabled) => CanWrite && State is { Discovery: var discovery } &&
        (enabled != discovery.Enabled || enabled && !discovery.IsRunning);

    [RelayCommand(CanExecute = nameof(CanCreateProposal))]
    private Task CreateProposalAsync(CreateDirectPeerProposal? request, CancellationToken token) => request is not null && CanCreateProposal(request)
        ? WriteAsync(request, review =>
        {
            StoreProposal(review);
            ReviewedProposal = review;
        }, token, review => review.Terms == request.Terms && review.Initiator.InstanceId == request.Terms.BaselineSourceId, blocksInteraction: true)
        : Task.CompletedTask;

    private bool CanCreateProposal(CreateDirectPeerProposal? request) => CanWrite && request is not null &&
        State is { Discovery.IsRunning: true, LocalIdentity: { } local } current && request.Terms is { } terms &&
        terms.BaselineSourceId == local.InstanceId && terms.LibraryId == primaryCatalog &&
        terms.IsCompleteNativeReplica == NativeSourceCatalogId.HasValue &&
        current.Discovery.Candidates.Any(candidate => candidate.Id == request.CandidateId && candidate.Revision == request.ExpectedCandidateRevision);

    [RelayCommand(CanExecute = nameof(CanReviewProposal))]
    private void ReviewProposal(DirectPeerProposalReview? review)
    {
        if (CanReviewProposal(review))
            ReviewedProposal = review;
    }

    private bool CanReviewProposal(DirectPeerProposalReview? review) => IsActive && !IsWriting &&
        (review is null || State?.Proposals.Any(current => current == review) == true);

    [RelayCommand(CanExecute = nameof(CanDecideProposal))]
    private Task DecideProposalAsync(DirectPeerProposalChoice? choice, CancellationToken token)
    {
        if (choice is null || ReviewedProposal is not { } review || !CanDecideProposal(choice))
            return Task.CompletedTask;
        var request = new DecideDirectPeerProposal(review.ProposalId, review.Revision, review.TermsDigest, choice.Approve,
            choice.Approve ? choice.ConfirmedFingerprint?.Trim() : null);
        return WriteAsync(request, decision =>
        {
            StoreProposal(decision.Review);
            LastDecision = decision;
            if (ReviewedProposal == review)
                ReviewedProposal = decision.Review;
        }, token, decision => decision.Review.ProposalId == review.ProposalId && decision.Review.Revision >= review.Revision &&
            string.Equals(decision.Review.TermsDigest, review.TermsDigest, StringComparison.Ordinal), blocksInteraction: true);
    }

    private bool CanDecideProposal(DirectPeerProposalChoice? choice) => CanWrite && choice is not null && ReviewedProposal is
        { Status: DirectPeerProposalStatus.Pending, LocallyApproved: false } review && (!choice.Approve ||
            string.Equals(choice.ConfirmedFingerprint?.Trim(), review.Fingerprint, StringComparison.Ordinal));

    [RelayCommand(CanExecute = nameof(CanApproveReceivingRoot))]
    private Task ApproveReceivingRootAsync(string? path, CancellationToken token) => path is not null && CanApproveReceivingRoot(path)
        ? WriteAsync(new ApproveDirectPeerReceivingRoot(path), result =>
        {
            rootFence++;
            ReceivingRoots = [.. ReceivingRoots.Where(root => root.Id != result.Id).Append(result).OrderBy(root => root.AbsolutePath, StringComparer.Ordinal)];
            ApprovedRoot = result;
        }, token, result => result.Id != Guid.Empty, blocksInteraction: true)
        : Task.CompletedTask;

    private bool CanApproveReceivingRoot(string? path) => CanWrite && !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path);

    [RelayCommand(CanExecute = nameof(CanSelectAgreement))]
    private void SelectAgreement(Guid? agreement)
    {
        if (CanSelectAgreement(agreement))
            SelectedAgreementId = agreement;
    }

    private bool CanSelectAgreement(Guid? agreement) => IsActive && !IsWriting && (agreement is null || Agreement(agreement.Value) is not null);

    [RelayCommand(CanExecute = nameof(CanStartSync))]
    private Task StartSyncAsync(StartDirectPeerSync? request, CancellationToken token)
    {
        if (request is null || !CanStartSync(request))
            return Task.CompletedTask;
        var operation = Guid.NewGuid();
        return WriteAsync(request, admitted =>
        {
            LastSyncAdmission = admitted;
            UpdateAgreement(request.AgreementId, item => item with { LocalCatalogId = admitted.LocalCatalogId, SyncStage = admitted.Stage });
        }, token, admitted => admitted.JobId == operation && admitted.LocalCatalogId == request.LocalCatalogId &&
            SelectedAgreementId == request.AgreementId, blocksInteraction: true, operationId: operation);
    }

    private bool CanStartSync(StartDirectPeerSync? request)
    {
        if (!CanWrite || request is null || request.LocalCatalogId == Guid.Empty || State?.LocalIdentity is not { } local ||
            SelectedAgreement is not { IsRevoked: false, SyncStage: null } agreement || request.AgreementId != agreement.AgreementId ||
            request.ExpectedAgreementRevision != agreement.Revision || request.ReceivingRootId is { } root && !ReceivingRoots.Any(item => item.Id == root) ||
            request.ReceivingRootId is null && RequiresReceivingRoot(agreement, local.InstanceId))
            return false;
        return agreement.Terms.BaselineSourceId == local.InstanceId
            ? request.CatalogChoice == DirectPeerCatalogChoice.UseSourceCatalog &&
                request.LocalCatalogId == (agreement.Terms.IsCompleteNativeReplica ? NativeSourceCatalogId : agreement.Terms.LibraryId)
            : request.CatalogChoice is DirectPeerCatalogChoice.UseEmptyCatalog or DirectPeerCatalogChoice.CreateSeparateCatalog;
    }

    private bool RequiresReceivingRoot(DirectPeerAgreementProjection agreement, Guid local) =>
        agreement.Terms.IsCompleteNativeReplica ? agreement.Terms.BaselineSourceId != local :
        State?.Proposals.FirstOrDefault(proposal => proposal.ProposalId == agreement.AgreementId) is { } roles &&
        agreement.Terms.AudioDirections.HasFlag(roles.Initiator.InstanceId == local
            ? DirectPeerDirections.ResponderToInitiator : DirectPeerDirections.InitiatorToResponder);

    [RelayCommand(CanExecute = nameof(CanSelectCatalog))]
    private void SelectCatalog(Guid? agreement)
    {
        if (CanSelectCatalog(agreement))
            SelectedCatalog = agreement is { } id && SelectableCatalog(id) is { } target ? new(id, target) : null;
    }

    private bool CanSelectCatalog(Guid? agreement) => IsActive && !IsWriting && (agreement is null || SelectableCatalog(agreement.Value).HasValue);

    [RelayCommand(CanExecute = nameof(CanLoadConflicts), AllowConcurrentExecutions = true)]
    private Task LoadConflictsAsync(string? cursor, CancellationToken token) => SelectedAgreement is { } agreement && CanLoadConflicts(cursor)
        ? NativeConflictTarget is { } target ? ReadNativeConflictsAsync(target, token)
            : ReadAsync(new GetDirectPeerConflicts(agreement.AgreementId, cursor, 100), ConflictRead, page => Conflicts = page, token)
        : Task.CompletedTask;

    private bool CanLoadConflicts(string? cursor) => IsActive && SelectedAgreementId is { } agreement && SelectableCatalog(agreement).HasValue &&
        (cursor is null || NativeConflictTarget is null && string.Equals(cursor, Conflicts?.NextCursor, StringComparison.Ordinal));

    [RelayCommand(CanExecute = nameof(CanResolveConflict))]
    private Task ResolveConflictAsync(DirectPeerConflictChoice? choice, CancellationToken token)
    {
        if (choice is null || SelectedAgreementId is not { } agreement || !CanResolveConflict(choice))
            return Task.CompletedTask;
        var reviewed = choice.Reviewed;
        return WriteAsync(new ResolveDirectPeerConflict(agreement, reviewed.Id, reviewed.Revision, [.. reviewed.Heads.Select(head => head.Id)], choice.Resolution),
            result =>
            {
                LastResolution = result;
                DiscardQuery(ConflictRead);
                if (Conflicts is { } page)
                {
                    var retained = page.Conflicts.Where(item => item != reviewed);
                    Conflicts = page with { Conflicts = [.. result.RemainingConflict is { } remaining ? retained.Append(remaining) : retained] };
                }
                workspaceFence++;
            }, token, _ => SelectedAgreementId == agreement, blocksInteraction: true);
    }

    private bool CanResolveConflict(DirectPeerConflictChoice? choice) => CanWrite && choice is { Reviewed: { } review, Resolution: not null } &&
        SelectedAgreement is { IsRevoked: false } && Conflicts?.Conflicts.Contains(review) == true &&
        (choice.Resolution is not DirectPeerResolution.Keep kept || review.Heads.Any(head => head.Id == kept.Version));

    [RelayCommand(CanExecute = nameof(CanReviewAudioTrack), AllowConcurrentExecutions = true)]
    private Task ReviewAudioTrackAsync(Guid track, CancellationToken token)
    {
        if (SelectedAgreementId is not { } agreement || !CanReviewAudioTrack(track))
            return Task.CompletedTask;
        AudioReview = null;
        return ReadAsync(new GetDirectPeerAudioTrack(agreement, track), AudioRead, reviewed => AudioReview = reviewed,
            token, reviewed => reviewed.AgreementId == agreement && reviewed.TrackId == track && SelectedAgreementId == agreement);
    }

    private bool CanReviewAudioTrack(Guid track) => IsActive && track != Guid.Empty &&
        SelectedAgreement is { IsRevoked: false, BaselinePeerConfirmed: true, SyncStage: DirectPeerSyncStage.Incremental };

    [RelayCommand(CanExecute = nameof(CanRequestAudio))]
    private Task RequestAudioAsync(CancellationToken token)
    {
        if (AudioReview is not { } review || !CanRequestAudio())
            return Task.CompletedTask;
        var operation = Guid.NewGuid();
        return WriteAsync(new RequestDirectPeerAudio(review.AgreementId, review.AgreementRevision, review.TrackId, review.MediaVersion), result =>
        {
            LastAudioAdmission = result;
            if (AudioReview == review)
                AudioReview = null;
            workspaceFence++;
        }, token, result => result.AgreementId == review.AgreementId && result.TrackId == review.TrackId && result.TransferId == operation &&
            SelectedAgreementId == review.AgreementId, blocksInteraction: true, operationId: operation);
    }

    private bool CanRequestAudio() => CanWrite && AudioReview is { } review && SelectedAgreement is { IsRevoked: false } agreement &&
        agreement.AgreementId == review.AgreementId && agreement.Revision == review.AgreementRevision;

    [RelayCommand(CanExecute = nameof(CanRevokeAgreement))]
    private Task RevokeAgreementAsync(DirectPeerAgreementProjection? review, CancellationToken token) => review is not null && CanRevokeAgreement(review)
        ? WriteAsync(new RevokeDirectPeerAgreement(review.AgreementId, review.Revision), receipt =>
        {
            LastRevocation = receipt;
            UpdateAgreement(receipt.AgreementId, item => item with { IsRevoked = true, Revision = receipt.Revision, SyncStage = DirectPeerSyncStage.Revoked });
        }, token, receipt => receipt.AgreementId == review.AgreementId && receipt.Revision >= review.Revision, blocksInteraction: true)
        : Task.CompletedTask;

    private bool CanRevokeAgreement(DirectPeerAgreementProjection? review) => CanWrite && review is { IsRevoked: false } &&
        Agreement(review.AgreementId) is { IsRevoked: false } current && current.Revision == review.Revision;

    private DirectPeerAgreementProjection? Agreement(Guid id) => State?.Agreements.FirstOrDefault(item => item.AgreementId == id);

    private Guid? SelectableCatalog(Guid id) => Agreement(id) is { SnapshotId: not null } agreement &&
        (agreement.SyncStage is DirectPeerSyncStage.Incremental or DirectPeerSyncStage.Revoked || agreement.NativeReplica is { MetadataReady: true })
        ? agreement.LocalCatalogId : null;

    private void StoreProposal(DirectPeerProposalReview proposal) => UpdateWorkspace(current => current with
    {
        Proposals = [.. current.Proposals.Where(item => item.ProposalId != proposal.ProposalId).Append(proposal)
            .OrderByDescending(item => item.ExpiresAtUtc).ThenBy(item => item.ProposalId)]
    });

    private void UpdateAgreement(Guid id, Func<DirectPeerAgreementProjection, DirectPeerAgreementProjection> update) => UpdateWorkspace(current => current with
    {
        Agreements = [.. current.Agreements.Select(item => item.AgreementId == id ? update(item) : item)]
    });

    private void UpdateWorkspace(Func<DirectPeerState, DirectPeerState> update)
    {
        workspaceFence++;
        if (State is { } current)
            State = update(current);
    }

    partial void OnStateChanged(DirectPeerState? value)
    {
        if (SelectedAgreementId is { } id && Agreement(id) is null)
            SelectedAgreementId = null;
        if (SelectedCatalog is { } selected && SelectableCatalog(selected.AgreementId) != selected.LocalCatalogId)
            SelectedCatalog = null;
        OnPropertyChanged(nameof(SelectedAgreement));
        OnWriteAvailabilityChanged();
    }

    partial void OnSelectedAgreementIdChanged(Guid? value)
    {
        DiscardQuery(ConflictRead);
        DiscardQuery(AudioRead);
        ClearNativeConflicts();
        Conflicts = null;
        AudioReview = null;
        LastResolution = null;
        LastSyncAdmission = null;
        LastAudioAdmission = null;
        OnPropertyChanged(nameof(SelectedAgreement));
        OnWriteAvailabilityChanged();
    }

    partial void OnReviewedProposalChanged(DirectPeerProposalReview? value) => DecideProposalCommand.NotifyCanExecuteChanged();
    partial void OnAudioReviewChanged(DirectPeerAudioTrackReview? value) => RequestAudioCommand.NotifyCanExecuteChanged();
    partial void OnReceivingRootsChanged(ImmutableArray<DirectPeerReceivingRoot> value) => StartSyncCommand.NotifyCanExecuteChanged();
    partial void OnNativeSourceCatalogIdChanged(Guid? value)
    {
        CreateProposalCommand.NotifyCanExecuteChanged();
        StartSyncCommand.NotifyCanExecuteChanged();
    }
    partial void OnConflictsChanged(DirectPeerConflictPage? value)
    {
        LoadConflictsCommand.NotifyCanExecuteChanged();
        ResolveConflictCommand.NotifyCanExecuteChanged();
    }

    protected override void OnWriteAvailabilityChanged()
    {
        SetDiscoveryCommand.NotifyCanExecuteChanged();
        CreateProposalCommand.NotifyCanExecuteChanged();
        ReviewProposalCommand.NotifyCanExecuteChanged();
        DecideProposalCommand.NotifyCanExecuteChanged();
        ApproveReceivingRootCommand.NotifyCanExecuteChanged();
        SelectAgreementCommand.NotifyCanExecuteChanged();
        StartSyncCommand.NotifyCanExecuteChanged();
        SelectCatalogCommand.NotifyCanExecuteChanged();
        LoadConflictsCommand.NotifyCanExecuteChanged();
        ResolveConflictCommand.NotifyCanExecuteChanged();
        ResolveNativeConflictCommand.NotifyCanExecuteChanged();
        ReviewAudioTrackCommand.NotifyCanExecuteChanged();
        RequestAudioCommand.NotifyCanExecuteChanged();
        RevokeAgreementCommand.NotifyCanExecuteChanged();
    }
}
