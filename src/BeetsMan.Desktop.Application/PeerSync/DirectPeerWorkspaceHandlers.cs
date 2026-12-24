using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Records the local discovery intent and the revision used to review a change.</summary>
/// <remarks>2026-11-29: Store FR-PEERSYNC-001#ac-discovery independently of shared library preferences.</remarks>
public sealed record DirectPeerDiscoveryPreference(bool Enabled, long Revision);

/// <summary>Reads and updates the desktop-local discovery intent on its store write lane.</summary>
/// <remarks>2026-11-29: Give the discovery command exclusive ownership of opt-in for FR-PEERSYNC-001#ac-discovery.</remarks>
public interface IDirectPeerDiscoveryPreferences
{
    /// <summary>Reads the saved choice, defaulting to disabled for a fresh desktop.</summary>
    Task<Outcome<DirectPeerDiscoveryPreference>> ReadDiscoveryAsync(CancellationToken token);

    /// <summary>Compares the reviewed revision and writes the requested setting if it changed.</summary>
    Task<Outcome<DirectPeerDiscoveryPreference>> WriteDiscoveryAsync(bool enabled, long expectedRevision, CancellationToken token);
}

/// <summary>Controls the desktop network lifetime separately from the durable discovery preference.</summary>
/// <remarks>2026-11-29: Start the authenticated endpoint and advertisements as one activation for FR-PEERSYNC-001#ac-discovery.</remarks>
public interface IDirectPeerDiscoveryNetwork
{
    /// <summary>Starts networking after consent is stored, or returns the typed failure to start.</summary>
    Task<Outcome<bool>> StartAsync(CancellationToken token);

    /// <summary>Authenticates a selected candidate and returns the durable review shared by both desktops.</summary>
    Task<Outcome<DirectPeerProposalReview>> CreateOfferAsync(CreateDirectPeerProposal command, CommandContext context, CancellationToken token);

    /// <summary>Stops advertisements and the endpoint, draining admitted connections before returning.</summary>
    ValueTask StopAsync();
}

/// <summary>Admits the native data plane under the same signed Direct workspace consent.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment selects complete native enrollment independently of the legacy catalog projection.</remarks>
public interface IDirectNativeBaselineWorkspace
{
    /// <summary>Retains the local destination and exact approved scope for resume.</summary>
    Task<Outcome<DirectPeerSyncAdmission>> AdmitAsync(DirectPeerPublicIdentity local, StartDirectPeerSync request, Guid operationId,
        CancellationToken token);

    /// <summary>Reads retained metadata and audio progress for the selected signed agreement.</summary>
    Task<Outcome<DirectNativeReplicaProgress?>> ReadProgressAsync(Guid agreementId, DirectPeerPublicIdentity local, CancellationToken token);
}

/// <summary>Routes hostless discovery and consent reads through the normal CQRS workspace.</summary>
/// <remarks>2026-11-29: Separate saved choice, current observations and authenticated consent for FR-PEERSYNC-001.</remarks>
/// <remarks>2026-11-30: Expose durable requests and progress for FR-PEERSYNC-001#ac-missing-audio.</remarks>
public sealed partial class DirectPeerWorkspaceHandlers(IDirectPeerDiscoveryPreferences preferences, IDirectPeerDiscoveryNetwork network,
    DirectPeerDiscoveryIndex index, DirectPeerIdentityService identities, DirectPeerAgreementJournal agreements, DirectPeerBaselineJournal baseline,
    DirectPeerRecordJournal records, TimeProvider clock, IDirectPeerAudioWorkspace? audio = null, IDirectNativeBaselineWorkspace? nativeBaseline = null)
    : IQueryHandler<GetDirectPeerState, DirectPeerState>, ICommandHandler<SetPeerDiscoveryEnabled, DirectPeerDiscoveryState>,
    ICommandHandler<CreateDirectPeerProposal, DirectPeerProposalReview>, IAsyncDisposable
{
    private readonly SemaphoreSlim lane = new(1, 1);
    private bool disposed;

    /// <summary>Registers the implemented startup-independent discovery routes.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes
        .RegisterQuery<GetDirectPeerState, DirectPeerState>(this)
        .RegisterCommand<SetPeerDiscoveryEnabled, DirectPeerDiscoveryState>(this)
        .RegisterCommand<CreateDirectPeerProposal, DirectPeerProposalReview>(this)
        .RegisterCommand<DecideDirectPeerProposal, DirectPeerProposalDecision>(this)
        .RegisterCommand<RevokeDirectPeerAgreement, DirectPeerRevocationReceipt>(this)
        .RegisterCommand<StartDirectPeerSync, DirectPeerSyncAdmission>(this)
        .RegisterQuery<GetDirectPeerCatalogPage, ImmutableArray<CatalogSnapshotRecord>>(this)
        .RegisterQuery<GetDirectPeerConflicts, DirectPeerConflictPage>(this)
        .RegisterCommand<ResolveDirectPeerConflict, DirectPeerResolutionReceipt>(this)
        .RegisterCommand<ApproveDirectPeerReceivingRoot, DirectPeerReceivingRoot>(this)
        .RegisterQuery<GetDirectPeerReceivingRoots, ImmutableArray<DirectPeerReceivingRoot>>(this)
        .RegisterQuery<GetDirectPeerAudioTrack, DirectPeerAudioTrackReview>(this)
        .RegisterCommand<RequestDirectPeerAudio, DirectPeerAudioAdmission>(this);

    /// <summary>Restores networking only when the saved preference enables it.</summary>
    public async Task<Outcome<DirectPeerDiscoveryState>> RestoreAsync(CancellationToken token)
    {
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (disposed)
                return WorkspaceClosed<DirectPeerDiscoveryState>();
            var saved = await preferences.ReadDiscoveryAsync(token).ConfigureAwait(false);
            return saved is Outcome<DirectPeerDiscoveryPreference>.Success current
                ? await ReconcileAsync(current.Value, token).ConfigureAwait(false)
                : LibraryBatchHandlers.CopyFailure<DirectPeerDiscoveryPreference, DirectPeerDiscoveryState>(saved);
        }
        finally { lane.Release(); }
    }

    /// <inheritdoc />
    public async Task<Outcome<DirectPeerDiscoveryState>> HandleAsync(SetPeerDiscoveryEnabled command, CommandContext context, CancellationToken token)
    {
        if (command.ExpectedPreferenceRevision < 0)
            return new Outcome<DirectPeerDiscoveryState>.Invalid([new("direct-peer-invalid-preference-revision", "ExpectedPreferenceRevision")]);

        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (disposed)
                return WorkspaceClosed<DirectPeerDiscoveryState>();
            var saved = await preferences.WriteDiscoveryAsync(command.Enabled, command.ExpectedPreferenceRevision, token).ConfigureAwait(false);
            return saved is Outcome<DirectPeerDiscoveryPreference>.Success current
                ? await ReconcileAsync(current.Value, CancellationToken.None).ConfigureAwait(false)
                : LibraryBatchHandlers.CopyFailure<DirectPeerDiscoveryPreference, DirectPeerDiscoveryState>(saved);
        }
        finally { lane.Release(); }
    }

    /// <inheritdoc />
    public async Task<Outcome<DirectPeerProposalReview>> HandleAsync(CreateDirectPeerProposal command, CommandContext context, CancellationToken token)
    {
        if (command.CandidateId == Guid.Empty || command.ExpectedCandidateRevision <= 0 || context.OperationId == Guid.Empty ||
            context.Request.CorrelationId == Guid.Empty || command.Terms is not { } terms || terms.LibraryId == Guid.Empty || terms.BaselineSourceId == Guid.Empty)
            return new Outcome<DirectPeerProposalReview>.Invalid([new("direct-peer-invalid-offer")]);

        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return disposed ? WorkspaceClosed<DirectPeerProposalReview>() : await network.CreateOfferAsync(command, context, token).ConfigureAwait(false);
        }
        finally { lane.Release(); }
    }

    /// <inheritdoc />
    public async Task<Outcome<DirectPeerState>> HandleAsync(GetDirectPeerState query, RequestContext context, CancellationToken token)
    {
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (disposed)
                return WorkspaceClosed<DirectPeerState>();
            if (query.AgreementId == Guid.Empty)
                return UnknownAgreement();
            var saved = await preferences.ReadDiscoveryAsync(token).ConfigureAwait(false);
            if (saved is not Outcome<DirectPeerDiscoveryPreference>.Success preference)
                return LibraryBatchHandlers.CopyFailure<DirectPeerDiscoveryPreference, DirectPeerState>(saved);

            var discovery = index.Read(preference.Value.Enabled, preference.Value.Revision);
            var identity = await identities.ReadRememberedAsync(token).ConfigureAwait(false);
            if (identity is not Outcome<DirectPeerIdentityRecord?>.Success local)
                return LibraryBatchHandlers.CopyFailure<DirectPeerIdentityRecord?, DirectPeerState>(identity);
            if (local.Value is null)
                return query.AgreementId is null ? new Outcome<DirectPeerState>.Success(new(discovery, [], [], [])) : UnknownAgreement();

            var read = await records.ReadWorkspaceAsync(query.AgreementId, token).ConfigureAwait(false);
            if (read is not Outcome<IReadOnlyList<DirectPeerWorkspaceEntry>>.Success committed)
                return LibraryBatchHandlers.CopyFailure<IReadOnlyList<DirectPeerWorkspaceEntry>, DirectPeerState>(read);
            var state = await AttachNativeProgressAsync(Describe(discovery, local.Value.Identity, committed.Value, query.AgreementId),
                local.Value.Identity, token).ConfigureAwait(false);
            return await AttachAudioTransfersAsync(state, local.Value.Identity.InstanceId, query.AgreementId, token).ConfigureAwait(false);
        }
        finally { lane.Release(); }
    }

    private async Task<Outcome<DirectPeerState>> AttachNativeProgressAsync(Outcome<DirectPeerState> result, DirectPeerPublicIdentity local,
        CancellationToken token)
    {
        if (nativeBaseline is null || result is not Outcome<DirectPeerState>.Success { Value: var state })
            return result;
        var entries = state.Agreements.ToBuilder();
        for (var index = 0; index < entries.Count; index++)
        {
            var agreement = entries[index];
            if (!agreement.Terms.IsCompleteNativeReplica)
                continue;
            var read = await nativeBaseline.ReadProgressAsync(agreement.AgreementId, local, token).ConfigureAwait(false);
            if (read is not Outcome<DirectNativeReplicaProgress?>.Success { Value: var progress })
                return LibraryBatchHandlers.CopyFailure<DirectNativeReplicaProgress?, DirectPeerState>(read);
            if (progress is not null)
                entries[index] = agreement with
                {
                    LocalCatalogId = progress.LocalCatalogId,
                    SnapshotId = progress.SnapshotId,
                    VerifiedBaselineRows = progress.MetadataRows,
                    TotalBaselineRows = progress.MetadataReady ? progress.MetadataRows : null,
                    SyncStage = agreement.IsRevoked ? DirectPeerSyncStage.Revoked : progress.Stage,
                    BaselinePeerConfirmed = progress.PeerConfirmed,
                    NativeReplica = progress
                };
        }
        return new Outcome<DirectPeerState>.Success(state with { Agreements = entries.ToImmutable() });
    }

    private Outcome<DirectPeerState> Describe(DirectPeerDiscoveryState discovery, DirectPeerPublicIdentity local,
        IReadOnlyList<DirectPeerWorkspaceEntry> entries, Guid? agreementId)
    {
        var now = clock.GetUtcNow();
        List<DirectPeerProposalReview> proposals = [];
        List<DirectPeerAgreementProjection> current = [];
        foreach (var (entry, value, conflicts) in entries)
        {
            var other = entry.Transcript.Initiator.InstanceId == local.InstanceId ? entry.Transcript.Responder : entry.Transcript.Initiator;
            if (!entry.ContainsPeerPair(local, other))
                return new Outcome<DirectPeerState>.DependencyFailure("direct-peer-store-identity-mismatch", false);
            var decision = entry.Describe(local.InstanceId, now);
            proposals.Add(decision.Review);
            if (entry.HasReciprocalConsent)
            {
                current.Add(new(entry.Transcript.ProposalId, other.Describe(), entry.Transcript.Terms, entry.Revision,
                    entry.Revocation is not null, value?.BoundCatalogId, value?.Manifest?.SnapshotId,
                    value?.VerifiedRows ?? 0, value?.Manifest?.RowCount, entry.Revocation is not null ? DirectPeerSyncStage.Revoked : value?.Stage,
                    value?.Checkpoints ?? [], conflicts) { BaselinePeerConfirmed = value?.PeerConfirmed == true });
            }
        }
        return agreementId.HasValue && current.Count == 0 ? UnknownAgreement() : new Outcome<DirectPeerState>.Success(new(discovery,
            [.. proposals.OrderByDescending(proposal => proposal.ExpiresAtUtc).ThenBy(proposal => proposal.ProposalId)], [.. current], [])
            { LocalIdentity = local.Describe() });
    }

    private async Task<Outcome<DirectPeerDiscoveryState>> ReconcileAsync(DirectPeerDiscoveryPreference current, CancellationToken token)
    {
        if (current.Enabled)
        {
            var started = await network.StartAsync(token).ConfigureAwait(false);
            if (started is not Outcome<bool>.Success)
                return LibraryBatchHandlers.CopyFailure<bool, DirectPeerDiscoveryState>(started);
        }
        else
            await network.StopAsync().ConfigureAwait(false);
        return new Outcome<DirectPeerDiscoveryState>.Success(index.Read(current.Enabled, current.Revision));
    }

    /// <summary>Stops the active workspace without changing its saved discovery preference.</summary>
    public async ValueTask DisposeAsync()
    {
        await lane.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed)
                return;
            disposed = true;
            await network.StopAsync().ConfigureAwait(false);
        }
        finally { lane.Release(); }
    }

    private static Outcome<DirectPeerState> UnknownAgreement() => new Outcome<DirectPeerState>.Invalid([new("direct-peer-agreement-unavailable", "AgreementId")]);

    private static Outcome<T> WorkspaceClosed<T>() => new Outcome<T>.DependencyFailure("direct-peer-workspace-closed", false);
}
