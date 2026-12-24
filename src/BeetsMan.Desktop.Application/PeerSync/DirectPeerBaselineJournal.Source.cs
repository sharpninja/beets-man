using System.Collections.Immutable;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Addresses the exact agreement, optional resume snapshot, and next durable row.</summary>
/// <remarks>2026-11-29: Bind resumption to FR-PEERSYNC-001#ac-library-baseline.</remarks>
public sealed record DirectPeerBaselinePull(Guid AgreementId, string ScopeDigest, Guid? SnapshotId, int Offset);

/// <summary>Identifies one pending receiver action and the only peer allowed to serve it.</summary>
/// <remarks>2026-11-29: Retry authenticated data for FR-PEERSYNC-001#ac-library-baseline.</remarks>
public sealed record DirectPeerPendingBaseline(DirectPeerBaselinePull Pull, DirectPeerPublicIdentity Peer);

public sealed partial class DirectPeerBaselineJournal
{
    /// <summary>Finds receiver jobs awaiting rows or an exact observed publication, using the currently active agreements.</summary>
    public Task<Outcome<IReadOnlyList<DirectPeerPendingBaseline>>> PendingReceiversAsync(DirectPeerPublicIdentity local, CancellationToken token) =>
        writes.ExecuteAsync<IReadOnlyList<DirectPeerPendingBaseline>>(repository =>
        {
            List<DirectPeerPendingBaseline> pending = [];
            foreach (var state in repository.List())
            {
                if (!state.IsActive || state.Transcript.Terms.BaselineSourceId == local.InstanceId || OtherEndpoint(state, local) is not { } source)
                    continue;
                var id = state.Transcript.ProposalId;
                if (repository.ReadBaseline(id) is { PeerConfirmed: false } progress)
                    pending.Add(new(new(id, state.TermsDigest, progress.Manifest?.SnapshotId, progress.VerifiedRows), source));
            }
            return new Outcome<IReadOnlyList<DirectPeerPendingBaseline>>.Success(pending);
        }, token);

    /// <summary>Pins the selected committed catalog on the first valid pull, or returns the already captured snapshot.</summary>
    public Task<Outcome<DirectPeerBaselineManifest>> CaptureSourceAsync(DirectPeerBaselinePull pull, DirectPeerPublicIdentity source,
        DirectPeerPublicIdentity authenticatedReceiver, CancellationToken token) => writes.ExecuteAsync<DirectPeerBaselineManifest>(repository =>
    {
        if (pull.Offset < 0 || pull.SnapshotId == Guid.Empty)
            return Invalid<DirectPeerBaselineManifest>("direct-peer-baseline-offset-mismatch");
        if (SourceAuthority(repository, pull.AgreementId, pull.ScopeDigest, source, authenticatedReceiver) is not { } terms ||
            repository.ReadBaseline(pull.AgreementId) is not { Job.Request.CatalogChoice: DirectPeerCatalogChoice.UseSourceCatalog } progress)
            return Unavailable<DirectPeerBaselineManifest>();
        if (progress.Manifest is { } captured)
            return (pull.SnapshotId == captured.SnapshotId || pull.SnapshotId is null && pull.Offset == 0) && pull.Offset <= captured.RowCount
                ? new Outcome<DirectPeerBaselineManifest>.Success(captured)
                : new Outcome<DirectPeerBaselineManifest>.Conflict("direct-peer-baseline-snapshot-mismatch", captured.RowCount);
        if (pull.SnapshotId is not null || pull.Offset != 0)
            return new Outcome<DirectPeerBaselineManifest>.Conflict("direct-peer-baseline-snapshot-mismatch", 0);

        // The initial ordered direct outbox starts at zero. Legacy catalog row revisions remain attached to their records.
        var manifest = new DirectPeerBaselineManifest(pull.AgreementId, terms.LibraryId, Guid.NewGuid(), source.InstanceId,
            authenticatedReceiver.InstanceId, 0, 0, string.Empty);
        var count = 0;
        foreach (var record in repository.ReadBaselineSource(terms.LibraryId, terms.RecordKinds))
        {
            token.ThrowIfCancellationRequested();
            ImmutableArray<byte> payload = [.. JsonSerializer.SerializeToUtf8Bytes(record)];
            if (DirectPeerBaselineProtocol.Decode(manifest, terms.RecordKinds, payload) is null)
                return Invalid<DirectPeerBaselineManifest>("direct-peer-baseline-source-invalid");
            repository.InsertBaselineRow(manifest, count, new(record, payload));
            count = checked(count + 1);
        }
        manifest = manifest with { RowCount = count };
        manifest = manifest with { Digest = DirectPeerBaselineProtocol.Digest(manifest, Rows()) };
        repository.SaveBaseline(manifest, count, DirectPeerSyncStage.VerifiedBaseline);
        return new Outcome<DirectPeerBaselineManifest>.Success(manifest);

        IEnumerable<ImmutableArray<byte>> Rows()
        {
            for (var offset = 0; offset < count; offset++)
            {
                token.ThrowIfCancellationRequested();
                yield return repository.FindBaselineRow(manifest, offset, terms.RecordKinds)?.Payload ??
                    throw new InvalidDataException("A captured baseline record is missing from its write transaction.");
            }
        }
    }, token);

    /// <summary>Reads one exact pinned source row after rechecking the active signed agreement and recipient.</summary>
    public Task<Outcome<ImmutableArray<byte>>> ReadSourceRowAsync(DirectPeerBaselinePull pull, DirectPeerBaselineManifest manifest, int offset,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer, CancellationToken token) => writes.ExecuteAsync<ImmutableArray<byte>>(repository =>
    {
        if (SourceAuthority(repository, pull.AgreementId, pull.ScopeDigest, local, peer) is not { } terms ||
            repository.ReadBaseline(pull.AgreementId)?.Manifest != manifest)
            return Unavailable<ImmutableArray<byte>>();
        if (offset < 0 || offset >= manifest.RowCount)
            return Invalid<ImmutableArray<byte>>("direct-peer-baseline-offset-mismatch");
        var row = repository.FindBaselineRow(manifest, offset, terms.RecordKinds);
        return row is not null ? new Outcome<ImmutableArray<byte>>.Success(row.Payload)
            : new Outcome<ImmutableArray<byte>>.DependencyFailure("direct-peer-baseline-source-row-missing", false);
    }, token);

    /// <summary>Commits the source catalog binding only after the peer reports the exact baseline digest.</summary>
    public Task<Outcome<bool>> ConfirmSourceAsync(DirectPeerBaselinePull pull, DirectPeerBaselineManifest manifest, string observedDigest,
        DirectPeerPublicIdentity source, DirectPeerPublicIdentity receiver, CancellationToken token) => writes.ExecuteAsync<bool>(repository =>
    {
        if (SourceAuthority(repository, pull.AgreementId, pull.ScopeDigest, source, receiver) is null ||
            repository.ReadBaseline(pull.AgreementId) is not { } progress)
            return Unavailable<bool>();
        if (progress.Manifest != manifest || !string.Equals(manifest.Digest, observedDigest, StringComparison.Ordinal))
            return Invalid<bool>("direct-peer-baseline-receipt-mismatch");
        if (progress.Stage == DirectPeerSyncStage.VerifiedBaseline)
        {
            repository.ActivateBaseline(progress.Job, manifest);
            repository.ConfirmBaselinePeer(manifest.AgreementId);
        }
        else if (progress is not { Stage: DirectPeerSyncStage.Incremental, PeerConfirmed: true })
            return Unavailable<bool>();
        return new Outcome<bool>.Success(true);
    }, token);

    /// <summary>Stops receiver replay only after the authenticated source acknowledges durable publication.</summary>
    public Task<Outcome<bool>> ConfirmReceiverAsync(DirectPeerBaselineManifest manifest, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity source, CancellationToken token) => writes.ExecuteAsync<bool>(repository =>
    {
        if (ReceiveAuthority(repository, manifest, local, source) is null ||
            repository.ReadBaseline(manifest.AgreementId) is not { Stage: DirectPeerSyncStage.Incremental } progress || progress.Manifest != manifest)
            return Unavailable<bool>();
        if (!progress.PeerConfirmed)
            repository.ConfirmBaselinePeer(manifest.AgreementId);
        return new Outcome<bool>.Success(true);
    }, token);

    private static DirectPeerTerms? SourceAuthority(IDirectPeerBaselineRepository repository, Guid agreementId, string digest,
        DirectPeerPublicIdentity source, DirectPeerPublicIdentity receiver)
    {
        var state = repository.Find(agreementId);
        return state is not null && !state.Transcript.Terms.IsCompleteNativeReplica &&
            state.AllowsPeer(agreementId, source, receiver, digest) && state.Transcript.Terms.BaselineSourceId == source.InstanceId
            ? state.Transcript.Terms : null;
    }
}
