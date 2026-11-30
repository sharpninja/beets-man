using System.Collections.Immutable;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Retains the local destination intent and the original admitted job identity.</summary>
/// <remarks>2026-11-29: Make baseline initiation replayable for FR-PEERSYNC-001#ac-library-baseline.</remarks>
public sealed record DirectPeerBaselineJob(Guid JobId, StartDirectPeerSync Request);

/// <summary>Reports baseline state as read from one desktop transaction.</summary>
/// <remarks>2026-11-29: Show isolated staging until catalog and checkpoints commit for FR-PEERSYNC-001#ac-library-baseline.</remarks>
public sealed record DirectPeerBaselineProgress(DirectPeerBaselineJob Job, DirectPeerBaselineManifest? Manifest, int VerifiedRows,
    DirectPeerSyncStage Stage, Guid? BoundCatalogId, ImmutableArray<DirectPeerCheckpoint> Checkpoints)
{
    /// <summary>Gets whether the authenticated peer durably recorded the same baseline publication.</summary>
    public bool PeerConfirmed { get; init; }
}

/// <summary>Identifies a persisted payload and its decoded catalog record.</summary>
/// <remarks>2026-11-29: Retain versioned catalog IDs and exact payload bytes for FR-PEERSYNC-001#ac-library-baseline.</remarks>
public sealed record DirectPeerBaselineRow(CatalogSnapshotRecord Record, ImmutableArray<byte> Payload);

/// <summary>Reads consent and writes the baseline, binding, and origin checkpoints on the desktop transaction lane.</summary>
/// <remarks>2026-11-29: Implement the scoped effects boundary for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
public interface IDirectPeerBaselineRepository
{
    /// <summary>Reads the verified signed agreement controlling all effects.</summary>
    DirectPeerAgreementState? Find(Guid agreementId);

    /// <summary>Lists verified signed agreements when selecting admitted receiver jobs.</summary>
    IReadOnlyList<DirectPeerAgreementState> List();

    /// <summary>Identifies an operation without interpreting receipts from another command.</summary>
    string? ReadAdmissionKind(Guid localInstanceId, Guid operationId);

    /// <summary>Reads the exact start request for a previously admitted local operation.</summary>
    DirectPeerBaselineJob? FindBaselineAdmission(Guid instanceId, Guid operationId);

    /// <summary>Commits the local job selection and command result together.</summary>
    void AddBaselineJob(Guid instanceId, DirectPeerBaselineJob job);

    /// <summary>Confirms that the selected destination remains eligible for publication.</summary>
    bool CatalogAvailable(Guid agreementId, Guid configuredCatalogId, StartDirectPeerSync selection);

    /// <summary>Reads binding, staged rows count and checkpoint state together.</summary>
    DirectPeerBaselineProgress? ReadBaseline(Guid agreementId);

    /// <summary>Pins the manifest and records the new verified row offset or full verification.</summary>
    void SaveBaseline(DirectPeerBaselineManifest manifest, int received, DirectPeerSyncStage stage);

    /// <summary>Reads one payload by its exact offset in the scoped snapshot.</summary>
    DirectPeerBaselineRow? FindBaselineRow(DirectPeerBaselineManifest manifest, int offset, DirectPeerRecordKinds allowed);

    /// <summary>Appends a validated row at its immutable offset.</summary>
    void InsertBaselineRow(DirectPeerBaselineManifest manifest, int offset, DirectPeerBaselineRow row);

    /// <summary>Publishes the catalog binding, snapshot and both starting checkpoints as one effect.</summary>
    void ActivateBaseline(DirectPeerBaselineJob job, DirectPeerBaselineManifest manifest);

    /// <summary>Reads a consistent set of committed source records without local draft overlays.</summary>
    IEnumerable<CatalogSnapshotRecord> ReadBaselineSource(Guid libraryId, DirectPeerRecordKinds kinds);

    /// <summary>Records that the peer committed the exact baseline before replying.</summary>
    void ConfirmBaselinePeer(Guid agreementId);
}
