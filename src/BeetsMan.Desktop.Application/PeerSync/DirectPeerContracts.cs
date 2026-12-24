using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Returns the local discovery and direct sync state, optionally scoped to an agreement.</summary>
/// <remarks>2026-11-29: Define the standalone query for FR-PEERSYNC-001#ac-discovery and ac-mutual-agreement.</remarks>
public sealed record GetDirectPeerState(Guid? AgreementId = null) : IQuery<DirectPeerState>;

/// <summary>Reads one live catalog interval from an activated direct agreement.</summary>
/// <remarks>2026-11-29: Surface the activated catalog and committed versions for FR-PEERSYNC-001#ac-library-baseline and ac-committed-records.</remarks>
public sealed record GetDirectPeerCatalogPage(Guid AgreementId, int Offset = 0, int Limit = CatalogFeedProtocol.MaximumPageSize)
    : IQuery<ImmutableArray<CatalogSnapshotRecord>>;

/// <summary>Reads a cursor page of retained conflicts for an approved library.</summary>
/// <remarks>2026-11-29: Define conflict inspection for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record GetDirectPeerConflicts(Guid AgreementId, string? Cursor, int PageSize) : IQuery<DirectPeerConflictPage>;

/// <summary>Updates the desktop's discovery preference at the displayed revision.</summary>
/// <remarks>2026-11-29: Define local opt-in for FR-PEERSYNC-001#ac-discovery.</remarks>
public sealed record SetPeerDiscoveryEnabled(bool Enabled, long ExpectedPreferenceRevision) : ICommand<DirectPeerDiscoveryState>;

/// <summary>Requests a review of one nearby application and the exact library terms.</summary>
/// <remarks>2026-11-29: Define the proposal command for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record CreateDirectPeerProposal(Guid CandidateId, long ExpectedCandidateRevision, DirectPeerTerms Terms)
    : ICommand<DirectPeerProposalReview>;

/// <summary>Submits the user's decision for the exact proposal and verification fingerprint they reviewed.</summary>
/// <remarks>2026-11-29: Preserve reviewed terms and identity for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DecideDirectPeerProposal(Guid ProposalId, long ExpectedRevision, string ReviewedTermsDigest, bool Approve,
    string? ConfirmedFingerprint) : ICommand<DirectPeerProposalDecision>;

/// <summary>Revokes further operations under one agreement.</summary>
/// <remarks>2026-11-29: Define durable revocation for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record RevokeDirectPeerAgreement(Guid AgreementId, long ExpectedRevision) : ICommand<DirectPeerRevocationReceipt>;

/// <summary>Admits or resumes sync for the approved scope and the user's local storage choices.</summary>
/// <remarks>2026-11-29: Require an explicit binding for FR-PEERSYNC-001#ac-library-baseline and ac-missing-audio.</remarks>
public sealed record StartDirectPeerSync(Guid AgreementId, long ExpectedAgreementRevision, Guid LocalCatalogId,
    DirectPeerCatalogChoice CatalogChoice, Guid? ReceivingRootId) : ICommand<DirectPeerSyncAdmission>;

/// <summary>Resolves one conflict against the exact set of versions presented to the user.</summary>
/// <remarks>2026-11-29: Define review preconditions for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record ResolveDirectPeerConflict(Guid AgreementId, string ConflictId, long ExpectedRevision,
    ImmutableArray<DirectPeerVersionId> ReviewedHeads, DirectPeerResolution Resolution) : ICommand<DirectPeerResolutionReceipt>;

/// <summary>Requests the missing bytes for a reviewed committed track version.</summary>
/// <remarks>2026-11-29: Define the direction-scoped file request for FR-PEERSYNC-001#ac-missing-audio.</remarks>
public sealed record RequestDirectPeerAudio(Guid AgreementId, long ExpectedAgreementRevision, Guid TrackId,
    DirectPeerVersionId ReviewedMediaVersion) : ICommand<DirectPeerAudioAdmission>;

/// <summary>Approves an existing local directory selected by the receiver for shared audio.</summary>
/// <remarks>2026-11-30: Assign a local root identity for FR-PEERSYNC-001#ac-missing-audio.</remarks>
public sealed record ApproveDirectPeerReceivingRoot(string AbsolutePath) : ICommand<DirectPeerReceivingRoot>;

/// <summary>Lists the receiver's previously approved local audio directories.</summary>
/// <remarks>2026-11-30: Keep root choices local for FR-PEERSYNC-001#ac-missing-audio.</remarks>
public sealed record GetDirectPeerReceivingRoots : IQuery<ImmutableArray<DirectPeerReceivingRoot>>;

/// <summary>Reads the current immutable track version under an agreement before requesting audio.</summary>
/// <remarks>2026-11-30: Supply exact review preconditions for FR-PEERSYNC-001#ac-missing-audio.</remarks>
public sealed record GetDirectPeerAudioTrack(Guid AgreementId, Guid TrackId) : IQuery<DirectPeerAudioTrackReview>;

/// <summary>Identifies an approved receiving directory on this device.</summary>
/// <remarks>2026-11-30: Persist the path behind the receiving-root ID for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
public sealed record DirectPeerReceivingRoot(Guid Id, string AbsolutePath);

/// <summary>Identifies the agreement revision, track version and receiving root covered by a review.</summary>
/// <remarks>2026-11-30: Bind the requested byte owner to FR-PEERSYNC-001#ac-missing-audio.</remarks>
public sealed record DirectPeerAudioTrackReview(Guid AgreementId, long AgreementRevision, Guid TrackId,
    DirectPeerVersionId MediaVersion, Guid ReceivingRootId);

/// <summary>Defines data directions relative to the immutable proposal roles.</summary>
/// <remarks>2026-11-29: Record the exact scope for FR-PEERSYNC-001#ac-mutual-agreement and ac-missing-audio.</remarks>
[Flags]
public enum DirectPeerDirections { None = 0, InitiatorToResponder = 1, ResponderToInitiator = 2 }

/// <summary>Defines the record families permitted under a direct agreement.</summary>
/// <remarks>2026-11-29: Scope committed operations for FR-PEERSYNC-001#ac-committed-records.</remarks>
[Flags]
public enum DirectPeerRecordKinds
{
    None = 0, Catalog = 1, Playlist = 2, Favorite = 4, ListeningHistory = 8,
    CompleteNativeReplicaV1 = 16
}

/// <summary>Specifies the reviewed origin library and the exact allowed data families and directions.</summary>
/// <remarks>2026-11-29: Bind proposal terms for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerTerms(Guid LibraryId, Guid BaselineSourceId, DirectPeerRecordKinds RecordKinds,
    DirectPeerDirections RecordDirections, DirectPeerDirections AudioDirections)
{
    /// <summary>Indicates that the reviewed scope requires a writable native catalog and all library audio.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment binds the new capability to the signed record scope.</remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsCompleteNativeReplica => (RecordKinds & DirectPeerRecordKinds.CompleteNativeReplicaV1) != 0;
}

/// <summary>Reports the currently visible discovery metadata without conferring access.</summary>
/// <remarks>2026-11-29: Give duplicate labels independent candidate IDs for FR-PEERSYNC-001#ac-discovery.</remarks>
public sealed record DirectPeerCandidate(Guid Id, string DisplayName, long Revision, DateTimeOffset ExpiresAtUtc);

/// <summary>Reports the effective preference and the current discovery observations.</summary>
/// <remarks>2026-11-29: Distinguish the saved preference from running discovery for FR-PEERSYNC-001#ac-discovery.</remarks>
public sealed record DirectPeerDiscoveryState(bool Enabled, bool IsRunning, long PreferenceRevision, long ObservationRevision,
    ImmutableArray<DirectPeerCandidate> Candidates);

/// <summary>Identifies an application key as displayed in a proposal review.</summary>
/// <remarks>2026-11-29: Surface stable identity without exposing key material for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerIdentity(Guid InstanceId, string PublicKeyDigest);

/// <summary>Describes the durable state of the current proposal.</summary>
/// <remarks>2026-11-29: Keep one-sided confirmation and terminal states separate for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public enum DirectPeerProposalStatus { Pending, Refused, Expired, Accepted, Revoked }

/// <summary>Returns the exact proposal both operators must verify and approve.</summary>
/// <remarks>2026-11-29: Bind visible consent to identities, terms and expiry for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerProposalReview(Guid ProposalId, long Revision, DirectPeerIdentity Initiator, DirectPeerIdentity Responder,
    DirectPeerTerms Terms, string TermsDigest, string Fingerprint, DateTimeOffset ExpiresAtUtc, DirectPeerProposalStatus Status,
    bool LocallyApproved, bool RemotelyApproved);

/// <summary>Returns the durable decision state, with an agreement ID after both verified approvals.</summary>
/// <remarks>2026-11-29: Keep early approval distinct from activation for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerProposalDecision(DirectPeerProposalReview Review, Guid? AgreementId);

/// <summary>Reports whether revoked control state still needs delivery to the peer.</summary>
/// <remarks>2026-11-29: Separate local revocation from peer observation for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerRevocationReceipt(Guid AgreementId, long Revision, bool AwaitingPeerObservation);

/// <summary>Defines how the receiving desktop will bind the shared catalog.</summary>
/// <remarks>2026-11-29: Preserve existing libraries for FR-PEERSYNC-001#ac-library-baseline.</remarks>
public enum DirectPeerCatalogChoice { UseSourceCatalog, UseEmptyCatalog, CreateSeparateCatalog }

/// <summary>Identifies the durable stage of a sync job.</summary>
/// <remarks>2026-11-29: Capture admission, activation and replay progress for FR-PEERSYNC-001#ac-library-baseline and ac-committed-records.</remarks>
public enum DirectPeerSyncStage { Admitted, StagingBaseline, VerifiedBaseline, Incremental, Revoked }

/// <summary>Returns stable job and storage identities for an admitted or resumed sync.</summary>
/// <remarks>2026-11-29: Preserve resumable work across retries for FR-PEERSYNC-001#ac-library-baseline.</remarks>
public sealed record DirectPeerSyncAdmission(Guid JobId, Guid LocalCatalogId, DirectPeerSyncStage Stage);

/// <summary>Returns the latest committed checkpoint for each authenticated origin.</summary>
/// <remarks>2026-11-29: Separate local durable effects and peer acknowledgment for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerCheckpoint(Guid OriginId, long ReceivedThrough, long PeerAcknowledgedThrough);

/// <summary>Separates available native metadata from retained, verified audio transfer progress.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-native-pending-track exposes a usable catalog before all audio is present.</remarks>
public sealed record DirectNativeReplicaProgress(Guid LocalCatalogId, Guid? SnapshotId, DirectPeerSyncStage Stage,
    bool MetadataReady, bool PeerConfirmed, int MetadataRows, int? AvailableAudioFiles, int? TotalAudioFiles);

/// <summary>Exposes effective agreement and sync state from each desktop's own repository.</summary>
/// <remarks>2026-11-29: Report durable state for FR-PEERSYNC-001#ac-mutual-agreement and ac-library-baseline.</remarks>
public sealed record DirectPeerAgreementProjection(Guid AgreementId, DirectPeerIdentity Peer, DirectPeerTerms Terms, long Revision,
    bool IsRevoked, Guid? LocalCatalogId, Guid? SnapshotId, int VerifiedBaselineRows, int? TotalBaselineRows, DirectPeerSyncStage? SyncStage,
    ImmutableArray<DirectPeerCheckpoint> Checkpoints, int OpenConflicts)
{
    /// <summary>Gets whether the authenticated peer durably observed the exact applied baseline.</summary>
    public bool BaselinePeerConfirmed { get; init; }

    /// <summary>Gets native replication progress when complete native replication was agreed.</summary>
    public DirectNativeReplicaProgress? NativeReplica { get; init; }
}

/// <summary>Provides the immutable direct sync workspace projection.</summary>
/// <remarks>2026-11-29: Present discovery, proposals, durable agreements and file progress for FR-PEERSYNC-001.</remarks>
public sealed record DirectPeerState(DirectPeerDiscoveryState Discovery, ImmutableArray<DirectPeerProposalReview> Proposals,
    ImmutableArray<DirectPeerAgreementProjection> Agreements, ImmutableArray<DirectPeerAudioAdmission> Transfers)
{
    /// <summary>Gets the remembered local public identity when a proposal uses this desktop as its baseline source.</summary>
    public DirectPeerIdentity? LocalIdentity { get; init; }
}

/// <summary>Identifies one immutable record version independently of its local revision.</summary>
/// <remarks>2026-11-29: Preserve version lineage for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerVersionId(Guid OriginId, Guid OperationId);

/// <summary>Contains a reviewed value or tombstone in the record family's canonical representation.</summary>
/// <remarks>2026-11-29: Retain complete heads for comparison and resolution under FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerRecordValue(bool Tombstone, ImmutableArray<byte> CanonicalValue);

/// <summary>Contains the stable identity and full contents of a reviewed conflict head.</summary>
/// <remarks>2026-11-29: Preserve competing versions for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerVersion(DirectPeerVersionId Id, DirectPeerRecordValue Value);

/// <summary>Identifies a conflict tied to its exact head set.</summary>
/// <remarks>2026-11-29: Provide a revision precondition for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerConflict(string Id, long Revision, DirectPeerRecordKinds RecordKind, Guid RecordId, ImmutableArray<DirectPeerVersion> Heads);

/// <summary>Returns a stable conflict page for the authorized scope.</summary>
/// <remarks>2026-11-29: Bound conflict reads for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerConflictPage(ImmutableArray<DirectPeerConflict> Conflicts, string? NextCursor);

/// <summary>Specifies which reviewed version to keep or the merged value to publish.</summary>
/// <remarks>2026-11-29: Define explicit conflict resolution for FR-PEERSYNC-001#ac-committed-records.</remarks>
public abstract record DirectPeerResolution
{
    private DirectPeerResolution() { }

    /// <summary>Publishes a resolution using an existing reviewed head's exact value.</summary>
    public sealed record Keep(DirectPeerVersionId Version) : DirectPeerResolution;

    /// <summary>Publishes a validated merged value referencing all reviewed heads.</summary>
    public sealed record Merge(DirectPeerRecordValue Value) : DirectPeerResolution;
}

/// <summary>Returns the committed resolution and any remaining conflict.</summary>
/// <remarks>2026-11-29: Keep a durable operation identity for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerResolutionReceipt(Guid OperationId, DirectPeerVersionId Version, DirectPeerConflict? RemainingConflict);

/// <summary>Returns a transfer identity and resumable progress, or a receipt for already available bytes.</summary>
/// <remarks>2026-11-29: Preserve verified offsets and exact content identity for FR-PEERSYNC-001#ac-missing-audio.</remarks>
public sealed record DirectPeerAudioAdmission(Guid AgreementId, Guid TrackId, Guid? TransferId, DirectPeerAudioStatus Status,
    long VerifiedBytes, long? TotalBytes, string? ContentDigest)
{
    /// <summary>Gets the typed reason if a queued transfer cannot continue.</summary>
    /// <remarks>2026-11-30: Project terminal transfer issues for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    public string? FailureCode { get; init; }
}
