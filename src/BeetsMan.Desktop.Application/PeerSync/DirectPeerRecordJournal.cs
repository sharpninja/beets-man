using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Owns record ancestry, ordered effects, immutable receive receipts and delivery checkpoints.</summary>
/// <remarks>2026-11-29: Use one local repository transaction for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
public interface IDirectPeerRecordRepository
{
    /// <summary>Reads the verified agreement for this record scope.</summary>
    DirectPeerAgreementState? Find(Guid agreementId);

    /// <summary>Lists verified agreements when selecting live replication streams.</summary>
    IReadOnlyList<DirectPeerAgreementState> List();

    /// <summary>Reads the captured or activated snapshot and its origin cursors.</summary>
    DirectPeerBaselineProgress? ReadBaseline(Guid agreementId);

    /// <summary>Returns the deterministic version of an entity present at capture.</summary>
    DirectPeerVersion? FindBaselineVersion(DirectPeerBaselineManifest manifest, DirectPeerRecordKey record);

    /// <summary>Lists captured entity keys and their original offsets without decoding record payloads.</summary>
    IReadOnlyDictionary<DirectPeerRecordKey, int> ListBaselineOffsets(DirectPeerBaselineManifest manifest);

    /// <summary>Reads a captured catalog row at its exact offset.</summary>
    DirectPeerBaselineRow? FindBaselineRow(DirectPeerBaselineManifest manifest, int offset, DirectPeerRecordKinds allowed);

    /// <summary>Lists records with at least one committed edition in the active snapshot.</summary>
    IReadOnlyList<DirectPeerRecordKey> ListModifiedRecords(DirectPeerBaselineManifest manifest);

    /// <summary>Lists record keys that previously retained competing versions in a receive receipt.</summary>
    IReadOnlyList<DirectPeerRecordKey> ListConflictCandidates(DirectPeerBaselineManifest manifest);

    /// <summary>Reads all authored and received versions of one scoped stable record.</summary>
    IReadOnlyList<DirectPeerRecordOperation> ListVersions(DirectPeerBaselineManifest manifest, DirectPeerRecordKey record);

    /// <summary>Finds a version by its exact author and operation identity.</summary>
    DirectPeerRecordOperation? FindOperation(Guid agreement, DirectPeerVersionId version);

    /// <summary>Returns the original result of a received operation.</summary>
    DirectPeerRecordReceipt? FindReceipt(Guid agreement, DirectPeerVersionId version);

    /// <summary>Reads the type of an admitted operation across the peer commands.</summary>
    string? ReadAdmissionKind(Guid localInstanceId, Guid operationId);

    /// <summary>Reads the original result of a locally committed conflict resolution.</summary>
    DirectPeerResolutionAdmission? FindResolution(Guid localInstanceId, Guid operationId);

    /// <summary>Stores the original reviewed intent and outcome in the same transaction as its newly authored version.</summary>
    void AddResolution(Guid localInstanceId, DirectPeerResolutionAdmission admission);

    /// <summary>Returns the highest issued sequence of a locally authored operation.</summary>
    long AuthoredThrough(Guid agreement, Guid origin);

    /// <summary>Reads only locally authored operations in the requested ordered interval.</summary>
    ImmutableArray<DirectPeerRecordOperation> ReadAuthored(Guid agreement, Guid origin, long after, long upper, int limit);

    /// <summary>Stores the immutable operation and its local outbox membership.</summary>
    void AddOperation(DirectPeerRecordOperation operation, bool authoredHere);

    /// <summary>Commits the operation, receipt, and next receive position on one write lane.</summary>
    void CommitReceive(DirectPeerBaselineManifest manifest, DirectPeerRecordOperation operation, DirectPeerRecordReceipt receipt);

    /// <summary>Records an authenticated peer's latest contiguous observation of local delivery.</summary>
    void AdvanceAcknowledgment(DirectPeerBaselineManifest manifest, Guid origin, long through);
}

/// <summary>Applies idempotent direct record commits to the active catalog's durable version graph.</summary>
/// <remarks>2026-11-29: Bind source commit, conflict ancestry and receipt replay for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed partial class DirectPeerRecordJournal(IWriteUnitOfWork<IDirectPeerRecordRepository> writes)
{
    /// <summary>Reads a successor page containing only commits authored by the identified local desktop.</summary>
    public Task<Outcome<DirectPeerRecordPage>> ReadOutboxAsync(Guid agreement, string digest, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity peer, long after, long? upper, int limit, CancellationToken token, Guid? snapshotId = null) =>
        writes.ExecuteAsync<DirectPeerRecordPage>(repository =>
    {
        if (Authorized(repository, agreement, digest, local, peer, local.InstanceId) is not { Manifest: { } manifest } ||
            snapshotId.HasValue && snapshotId.Value != manifest.SnapshotId)
            return Unavailable<DirectPeerRecordPage>();
        var captured = Math.Max(manifest.SourceId == local.InstanceId ? manifest.SourceThroughSequence : 0, repository.AuthoredThrough(agreement, local.InstanceId));
        var bound = upper ?? captured;
        if (after < 0 || bound < after || bound > captured || limit is < 1 or > 100)
            return Invalid<DirectPeerRecordPage>("direct-peer-operation-range-invalid");
        var page = repository.ReadAuthored(agreement, local.InstanceId, after, bound, limit);
        if (page.Length != Math.Min(limit, bound - after) || page.Where((item, position) => item.Sequence != after + position + 1).Any())
            return new Outcome<DirectPeerRecordPage>.DependencyFailure("direct-peer-outbox-incomplete", false);
        return new Outcome<DirectPeerRecordPage>.Success(new(after, bound, page));
    }, token);

    /// <summary>Receives a committed remote operation and returns its durable receipt.</summary>
    public Task<Outcome<DirectPeerRecordReceipt>> ReceiveAsync(DirectPeerRecordOperation operation, string digest, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedOrigin, CancellationToken token) => writes.ExecuteAsync(repository =>
            ApplyInTransaction(repository, operation, digest, local, authenticatedOrigin), token);

    /// <summary>Validates the active scope, ancestry, and sequence before advancing any durable receive effect.</summary>
    public static Outcome<DirectPeerRecordReceipt> ApplyInTransaction(IDirectPeerRecordRepository repository, DirectPeerRecordOperation operation,
        string digest, DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedOrigin)
    {
        var scope = Authorized(repository, operation.AgreementId, digest, local, authenticatedOrigin, authenticatedOrigin.InstanceId);
        if (scope is not { Manifest: { } manifest } || operation.Version?.OriginId != authenticatedOrigin.InstanceId)
            return Unavailable<DirectPeerRecordReceipt>();
        var terms = repository.Find(operation.AgreementId)!.Transcript.Terms;
        if (DirectPeerRecordProtocol.Validate(operation, manifest, terms.RecordKinds) is null)
            return Invalid<DirectPeerRecordReceipt>("direct-peer-operation-invalid");
        if (repository.FindReceipt(operation.AgreementId, operation.Version) is { } prior)
            return prior.Sequence == operation.Sequence && string.Equals(prior.PayloadDigest, operation.PayloadDigest, StringComparison.Ordinal)
                ? new Outcome<DirectPeerRecordReceipt>.Success(prior)
                : Conflict<DirectPeerRecordReceipt>("direct-peer-operation-intent-mismatch");

        var checkpoint = scope.Checkpoints.Single(cursor => cursor.OriginId == authenticatedOrigin.InstanceId).ReceivedThrough;
        if (operation.Sequence <= checkpoint)
            return Conflict<DirectPeerRecordReceipt>("direct-peer-operation-intent-mismatch", checkpoint);
        if (operation.Sequence - 1 != checkpoint)
            return Conflict<DirectPeerRecordReceipt>("direct-peer-operation-sequence-gap", checkpoint);
        var existing = KnownVersions(repository, manifest, operation.Record);
        if (operation.Parents.Any(parent => !existing.Versions.Any(version => version.Id == parent)) ||
            existing.Versions.Length > 0 && operation.Parents.IsEmpty && operation.Record.Kind != CatalogEntityKind.Play &&
            !IsCompatibleArtistCreation(repository, manifest, operation))
            return Conflict<DirectPeerRecordReceipt>("direct-peer-record-missing-parent", checkpoint);

        var parents = operation.Parents.ToHashSet();
        ImmutableArray<DirectPeerVersion> heads = [.. existing.Heads.Where(head => !parents.Contains(head.Id)), DirectPeerRecordProtocol.AsVersion(operation)];
        var conflict = DirectPeerRecordProtocol.ConflictId(operation.AgreementId, operation.Record, heads);
        var receipt = new DirectPeerRecordReceipt(operation.AgreementId, operation.LibraryId, operation.SnapshotId, operation.Version, operation.Record,
            operation.Sequence, operation.PayloadDigest, conflict);
        repository.CommitReceive(manifest, operation, receipt);
        return new Outcome<DirectPeerRecordReceipt>.Success(receipt);
    }

    /// <summary>Accepts a matching artist's independent initial creation from the other origin.</summary>
    /// <remarks>2026-11-30: Allow compatible offline artist creation for FR-PEERSYNC-001#ac-committed-records while fencing missing parents on existing records.</remarks>
    private static bool IsCompatibleArtistCreation(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest, DirectPeerRecordOperation operation)
    {
        if (operation.Record.Kind != CatalogEntityKind.Artist || operation.Tombstone || repository.FindBaselineVersion(manifest, operation.Record) is not null)
            return false;
        var roots = repository.ListVersions(manifest, operation.Record).Where(version => version.Parents.IsEmpty).ToArray();
        return roots.Length > 0 && roots.All(root => root.Version.OriginId != operation.Version.OriginId && !root.Tombstone &&
            root.Payload.AsSpan().SequenceEqual(operation.Payload.AsSpan()));
    }

    /// <summary>Reads the competing heads of a record, including a record retained after revocation.</summary>
    public Task<Outcome<DirectPeerRecordHeads>> ReadHeadsAsync(Guid agreement, DirectPeerRecordKey record, DirectPeerPublicIdentity local,
        CancellationToken token) => writes.ExecuteAsync<DirectPeerRecordHeads>(repository =>
    {
        var state = repository.Find(agreement);
        if (state is not { HasReciprocalConsent: true } || Endpoint(state, local) is null ||
            repository.ReadBaseline(agreement) is not { BoundCatalogId: not null, Manifest: { } manifest } ||
            !DirectPeerBaselineProtocol.Allowed(record.Kind, state.Transcript.Terms.RecordKinds))
            return Unavailable<DirectPeerRecordHeads>();
        var heads = KnownVersions(repository, manifest, record).Heads;
        return new Outcome<DirectPeerRecordHeads>.Success(new(heads, DirectPeerRecordProtocol.ConflictId(agreement, record, heads)));
    }, token);

    /// <summary>Advances the authored checkpoint only for an authenticated contiguous receipt within the issued range.</summary>
    public Task<Outcome<long>> AcknowledgeAsync(Guid agreement, string digest, DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer,
        long through, CancellationToken token, Guid? snapshotId = null) => writes.ExecuteAsync<long>(repository =>
    {
        if (Authorized(repository, agreement, digest, local, peer, local.InstanceId) is not { Manifest: { } manifest } progress ||
            snapshotId.HasValue && snapshotId.Value != manifest.SnapshotId)
            return Unavailable<long>();
        var current = progress.Checkpoints.Single(cursor => cursor.OriginId == local.InstanceId).PeerAcknowledgedThrough;
        var issued = Math.Max(manifest.SourceId == local.InstanceId ? manifest.SourceThroughSequence : 0, repository.AuthoredThrough(agreement, local.InstanceId));
        if (through < 0 || through > issued)
            return Invalid<long>("direct-peer-acknowledgment-out-of-range");
        if (through > current)
            repository.AdvanceAcknowledgment(manifest, local.InstanceId, through);
        return new Outcome<long>.Success(Math.Max(through, current));
    }, token);

    /// <summary>Appends a committed local record on its caller's existing write lane.</summary>
    public static Outcome<DirectPeerRecordOperation> AppendInTransaction(IDirectPeerRecordRepository repository, Guid agreement,
        DirectPeerPublicIdentity local, Guid root, CatalogFeedChange change, ImmutableArray<DirectPeerVersionId>? reviewedHeads = null)
    {
        var state = repository.Find(agreement);
        if (state is not { IsActive: true } || Endpoint(state, local) is null || !CanPublish(state, local.InstanceId) ||
            !DirectPeerBaselineProtocol.Allowed(change.Kind, state.Transcript.Terms.RecordKinds) ||
            repository.ReadBaseline(agreement) is not { Manifest: { } manifest } baseline ||
            baseline.Stage != DirectPeerSyncStage.Incremental && !(baseline.Stage == DirectPeerSyncStage.VerifiedBaseline && manifest.SourceId == local.InstanceId))
            return Unavailable<DirectPeerRecordOperation>();
        var key = new DirectPeerRecordKey(change.Kind, change.RecordId);
        var sequence = checked(Math.Max(repository.AuthoredThrough(agreement, local.InstanceId), manifest.SourceId == local.InstanceId ? manifest.SourceThroughSequence : 0) + 1);
        var candidate = DirectPeerRecordProtocol.Create(manifest, local.InstanceId, root, sequence, change, []);
        if (repository.FindOperation(agreement, candidate.Version) is { } prior)
            return prior.Payload.AsSpan().SequenceEqual(candidate.Payload.AsSpan()) &&
                (!reviewedHeads.HasValue || prior.Parents.SequenceEqual(DirectPeerRecordProtocol.Ordered(reviewedHeads.Value)))
                ? new Outcome<DirectPeerRecordOperation>.Success(prior) : Conflict<DirectPeerRecordOperation>("direct-peer-operation-intent-mismatch");

        var known = KnownVersions(repository, manifest, key);
        var heads = DirectPeerRecordProtocol.Ordered(known.Heads.Select(head => head.Id)).ToImmutableArray();
        if (reviewedHeads.HasValue ? !heads.SequenceEqual(DirectPeerRecordProtocol.Ordered(reviewedHeads.Value)) :
            DirectPeerRecordProtocol.ConflictId(agreement, key, known.Heads) is not null)
            return Conflict<DirectPeerRecordOperation>("direct-peer-record-review-required");
        var operation = DirectPeerRecordProtocol.Create(manifest, local.InstanceId, root, sequence, change, heads);
        if (DirectPeerRecordProtocol.Validate(operation, manifest, state.Transcript.Terms.RecordKinds) is null)
            return Invalid<DirectPeerRecordOperation>("direct-peer-operation-invalid");
        repository.AddOperation(operation, authoredHere: true);
        return new Outcome<DirectPeerRecordOperation>.Success(operation);
    }

    private static (ImmutableArray<DirectPeerVersion> Versions, ImmutableArray<DirectPeerVersion> Heads) KnownVersions(
        IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest, DirectPeerRecordKey record,
        IReadOnlyList<DirectPeerRecordOperation>? knownOperations = null)
    {
        var operations = knownOperations ?? repository.ListVersions(manifest, record);
        var ancestors = operations.SelectMany(operation => operation.Parents).ToHashSet();
        var versions = operations.Select(DirectPeerRecordProtocol.AsVersion);
        if (repository.FindBaselineVersion(manifest, record) is { } baseline)
            versions = versions.Prepend(baseline);
        var all = versions.OrderBy(version => version.Id.OriginId).ThenBy(version => version.Id.OperationId).ToImmutableArray();
        return (all, [.. all.Where(version => !ancestors.Contains(version.Id))]);
    }

    private static DirectPeerBaselineProgress? Authorized(IDirectPeerRecordRepository repository, Guid agreement, string digest,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer, Guid author)
    {
        var state = repository.Find(agreement);
        return state is not null && state.AllowsPeer(agreement, local, peer, digest) && CanPublish(state, author) &&
            repository.ReadBaseline(agreement) is { Stage: DirectPeerSyncStage.Incremental, PeerConfirmed: true } progress ? progress : null;
    }

    private static DirectPeerPublicIdentity? Endpoint(DirectPeerAgreementState state, DirectPeerPublicIdentity local)
    {
        var other = local.InstanceId == state.Transcript.Initiator.InstanceId ? state.Transcript.Responder : state.Transcript.Initiator;
        return state.ContainsPeerPair(local, other) ? other : null;
    }

    private static bool CanPublish(DirectPeerAgreementState state, Guid author) => state.Transcript.Terms.RecordDirections.HasFlag(
        author == state.Transcript.Initiator.InstanceId ? DirectPeerDirections.InitiatorToResponder : DirectPeerDirections.ResponderToInitiator);

    private static Outcome<T>.Invalid Invalid<T>(string code) => new([new(code)]);
    private static Outcome<T>.Invalid Unavailable<T>() => Invalid<T>("direct-peer-record-authority-unavailable");
    private static Outcome<T>.Conflict Conflict<T>(string code, long? sequence = null) => new(code, sequence);
}
