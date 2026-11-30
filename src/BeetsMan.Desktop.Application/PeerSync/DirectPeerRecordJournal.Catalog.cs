using System.Collections.Immutable;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Contains the synchronized state and retained conflict count for a verified agreement.</summary>
/// <remarks>2026-11-29: Keep the agreement revision, binding and conflict count coherent for FR-PEERSYNC-001.</remarks>
public sealed record DirectPeerWorkspaceEntry(DirectPeerAgreementState Agreement, DirectPeerBaselineProgress? Baseline, int OpenConflicts);

public sealed partial class DirectPeerRecordJournal
{
    /// <summary>Reads the current signed agreement, activated storage, and open conflicts on the same write lane.</summary>
    public Task<Outcome<IReadOnlyList<DirectPeerWorkspaceEntry>>> ReadWorkspaceAsync(Guid? scope, CancellationToken token) =>
        writes.ExecuteAsync<IReadOnlyList<DirectPeerWorkspaceEntry>>(repository =>
        {
            var agreements = scope is null ? repository.List() : repository.Find(scope.Value) is { } found ? [found] : [];
            List<DirectPeerWorkspaceEntry> entries = [];
            foreach (var agreement in agreements)
            {
                token.ThrowIfCancellationRequested();
                var progress = agreement.HasReciprocalConsent ? repository.ReadBaseline(agreement.Transcript.ProposalId) : null;
                var count = progress is { BoundCatalogId: not null, Manifest: { } manifest } ? OpenConflicts(repository, manifest).Count() : 0;
                entries.Add(new(agreement, progress, count));
            }
            return new Outcome<IReadOnlyList<DirectPeerWorkspaceEntry>>.Success(entries);
        }, token);

    /// <summary>Reads the active shared catalog, including committed new rows and removals.</summary>
    /// <remarks>2026-11-29: Retain the most recent common version while concurrent edits await review for FR-PEERSYNC-001#ac-committed-records.</remarks>
    public Task<Outcome<ImmutableArray<CatalogSnapshotRecord>>> ReadCatalogAsync(GetDirectPeerCatalogPage query, DirectPeerPublicIdentity local,
        CancellationToken token) => writes.ExecuteAsync<ImmutableArray<CatalogSnapshotRecord>>(repository =>
    {
        var scope = repository.Find(query.AgreementId);
        if (scope is not { HasReciprocalConsent: true } || Endpoint(scope, local) is null)
            return Unavailable<ImmutableArray<CatalogSnapshotRecord>>();
        if (query.Offset < 0 || query.Limit is < 1 or > CatalogFeedProtocol.MaximumPageSize)
            return Invalid<ImmutableArray<CatalogSnapshotRecord>>("direct-peer-baseline-page-invalid");
        if (repository.ReadBaseline(query.AgreementId) is not { BoundCatalogId: not null, Manifest: { } manifest })
            return new Outcome<ImmutableArray<CatalogSnapshotRecord>>.Success([]);

        var offsets = repository.ListBaselineOffsets(manifest);
        var changed = repository.ListModifiedRecords(manifest).ToHashSet();
        var result = ImmutableArray.CreateBuilder<CatalogSnapshotRecord>(query.Limit);
        var skip = query.Offset;
        foreach (var key in offsets.Keys.Union(changed).OrderBy(key => key.Kind).ThenBy(key => key.RecordId))
        {
            token.ThrowIfCancellationRequested();
            CatalogSnapshotRecord? published;
            if (changed.Contains(key))
            {
                published = EffectiveRow(repository, manifest, key, offsets, scope.Transcript.Terms.RecordKinds);
                if (published is null)
                    continue;
            }
            else
            {
                if (skip > 0)
                {
                    skip--;
                    continue;
                }
                published = BaselineRow(repository, manifest, key, offsets, scope.Transcript.Terms.RecordKinds);
            }
            if (skip > 0)
            {
                skip--;
                continue;
            }
            result.Add(published);
            if (result.Count == query.Limit)
                break;
        }
        return new Outcome<ImmutableArray<CatalogSnapshotRecord>>.Success(result.ToImmutable());
    }, token);

    private static CatalogSnapshotRecord? EffectiveRow(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest,
        DirectPeerRecordKey key, IReadOnlyDictionary<DirectPeerRecordKey, int> offsets, DirectPeerRecordKinds kinds)
    {
        var operations = repository.ListVersions(manifest, key);
        var known = KnownVersions(repository, manifest, key, operations);
        var effective = DirectPeerRecordProtocol.ConflictId(manifest.AgreementId, key, known.Heads) is null ? known.Heads.FirstOrDefault() :
            LastCommonVersion(known.Versions, known.Heads, operations);
        if (effective is null || effective.Value.Tombstone)
            return null;
        var written = operations.FirstOrDefault(item => item.Version == effective.Id);
        if (written is null)
            return BaselineRow(repository, manifest, key, offsets, kinds);
        var change = DirectPeerRecordProtocol.Validate(written, manifest, kinds) ?? throw new InvalidDataException("The current direct catalog record is invalid.");
        return new(written.Sequence, change);
    }

    /// <summary>Reads the exact captured edition for a key whose record has no later visible update.</summary>
    /// <remarks>2026-11-30: Reuse baseline validation for FR-PEERSYNC-001#ac-committed-records grid reads.</remarks>
    public static CatalogSnapshotRecord BaselineRow(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest,
        DirectPeerRecordKey key, IReadOnlyDictionary<DirectPeerRecordKey, int> offsets, DirectPeerRecordKinds kinds) =>
        offsets.TryGetValue(key, out var offset) && repository.FindBaselineRow(manifest, offset, kinds) is { } row &&
        row.Record.Change.Kind == key.Kind && row.Record.Change.RecordId == key.RecordId ? row.Record :
            throw new InvalidDataException("The activated direct catalog row is missing.");

    private static DirectPeerVersion? LastCommonVersion(ImmutableArray<DirectPeerVersion> versions, ImmutableArray<DirectPeerVersion> heads,
        IReadOnlyList<DirectPeerRecordOperation> operations)
    {
        var parents = operations.ToDictionary(operation => operation.Version, operation => operation.Parents);
        var shared = Ancestors(heads[0].Id);
        foreach (var head in heads.Skip(1))
            shared.IntersectWith(Ancestors(head.Id));
        var superseded = shared.SelectMany(id => parents.GetValueOrDefault(id, [])).ToHashSet();
        shared.ExceptWith(superseded);
        return shared.Count == 1 ? versions.Single(version => shared.Contains(version.Id)) : null;

        HashSet<DirectPeerVersionId> Ancestors(DirectPeerVersionId head)
        {
            HashSet<DirectPeerVersionId> seen = [];
            Stack<DirectPeerVersionId> pending = new([head]);
            while (pending.TryPop(out var id))
                if (seen.Add(id) && parents.TryGetValue(id, out var older))
                    foreach (var parent in older)
                        pending.Push(parent);
            return seen;
        }
    }
}
