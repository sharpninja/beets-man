using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Returns the locally visible edition and the write fence for a single shared record.</summary>
/// <remarks>2026-11-30: Keep the two origins' sequence numbers separate from CQRS revisions for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerSelectedRecord(long Revision, CatalogFeedChange? Change, bool HasConflict)
{
    /// <summary>Gets the number of saved editions, with zero for an absent record.</summary>
    /// <remarks>2026-11-30: Use the visible playlist's own editions for FR-PEERSYNC-001#ac-committed-records.</remarks>
    public int EditionCount { get; init; }

    /// <summary>Gets the immutable version of the visible catalog value.</summary>
    /// <remarks>2026-11-30: Pin incoming audio to the reviewed track for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    public DirectPeerVersionId? Version { get; init; }
}

public sealed partial class DirectPeerRecordJournal
{
    /// <summary>Resolves a selected catalog from the verified active snapshot and local endpoint.</summary>
    /// <param name="repository">The active record repository transaction.</param>
    /// <param name="target">The selected agreement and local catalog binding.</param>
    /// <param name="local">The remembered local application identity.</param>
    /// <param name="write">Whether the caller needs active publication authority.</param>
    /// <param name="kind">The record kind required by the selected command, if any.</param>
    /// <returns>The verified binding or a typed catalog error.</returns>
    /// <remarks>2026-11-30: Check the selection at each scope boundary for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    public static Outcome<DirectPeerBaselineProgress> ResolveCatalogInTransaction(IDirectPeerRecordRepository repository, DirectPeerCatalogTarget target,
        DirectPeerPublicIdentity local, bool write, CatalogEntityKind? kind = null)
    {
        if (target.AgreementId == Guid.Empty || target.LocalCatalogId == Guid.Empty || repository.Find(target.AgreementId) is not { HasReciprocalConsent: true } agreement ||
            Endpoint(agreement, local) is null || repository.ReadBaseline(target.AgreementId) is not { Stage: DirectPeerSyncStage.Incremental, Manifest: not null } progress ||
            progress.BoundCatalogId != target.LocalCatalogId)
            return Invalid<DirectPeerBaselineProgress>("direct-peer-catalog-unavailable");
        if (kind is { } required && !DirectPeerBaselineProtocol.Allowed(required, agreement.Transcript.Terms.RecordKinds))
            return Invalid<DirectPeerBaselineProgress>("direct-peer-catalog-record-unavailable");
        if (write && (!agreement.IsActive || !CanPublish(agreement, local.InstanceId)))
            return Invalid<DirectPeerBaselineProgress>("direct-peer-catalog-read-only");
        return new Outcome<DirectPeerBaselineProgress>.Success(progress);
    }

    /// <summary>Reads the effective edition and the optimistic revision in the same transaction as a selected write.</summary>
    /// <remarks>2026-11-30: Count all retained editions so an intervening remote operation fences a stale edit for FR-PEERSYNC-001#ac-committed-records.</remarks>
    public static DirectPeerSelectedRecord ReadSelectedRecordInTransaction(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest,
        DirectPeerRecordKey key)
    {
        var operations = repository.ListVersions(manifest, key);
        var known = KnownVersions(repository, manifest, key, operations);
        var conflicted = DirectPeerRecordProtocol.ConflictId(manifest.AgreementId, key, known.Heads) is not null;
        var visible = conflicted ? LastCommonVersion(known.Versions, known.Heads, operations) : known.Heads.FirstOrDefault();
        var change = visible is null ? null : ReadResolutionValue(visible.Value, key) ?? throw new InvalidDataException("The selected direct catalog record is invalid.");
        return new(checked(1L + operations.Count), change, conflicted) { EditionCount = known.Versions.Length, Version = visible?.Id };
    }
}
