using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Pins the reviewed intent and original receipt of a local conflict resolution.</summary>
/// <remarks>2026-11-29: Preserve the outcome across restart for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerResolutionAdmission(Guid AgreementId, string IntentDigest, DirectPeerResolutionReceipt Receipt);

public sealed partial class DirectPeerRecordJournal
{
    /// <summary>Lists verified competing versions in stable conflict-ID order.</summary>
    public Task<Outcome<DirectPeerConflictPage>> ReadConflictsAsync(GetDirectPeerConflicts query, DirectPeerPublicIdentity local, CancellationToken token) =>
        writes.ExecuteAsync<DirectPeerConflictPage>(repository =>
        {
            var agreement = repository.Find(query.AgreementId);
            if (agreement is not { HasReciprocalConsent: true } || Endpoint(agreement, local) is null)
                return Unavailable<DirectPeerConflictPage>();
            if (query.PageSize is < 1 or > 100 || query.Cursor is not null && !IsDigest(query.Cursor))
                return Invalid<DirectPeerConflictPage>("direct-peer-conflict-page-invalid");
            if (repository.ReadBaseline(query.AgreementId) is not { BoundCatalogId: not null, Manifest: { } manifest })
                return new Outcome<DirectPeerConflictPage>.Success(new([], null));

            var page = OpenConflicts(repository, manifest).Select(item => item.Conflict)
                .Where(conflict => query.Cursor is null || string.CompareOrdinal(conflict.Id, query.Cursor) > 0)
                .OrderBy(conflict => conflict.Id, StringComparer.Ordinal).Take(query.PageSize + 1).ToArray();
            return new Outcome<DirectPeerConflictPage>.Success(new([.. page.Take(query.PageSize)],
                page.Length > query.PageSize ? page[query.PageSize - 1].Id : null));
        }, token);

    /// <summary>Publishes the selected value as a successor of the exact reviewed heads and returns the original receipt on retry.</summary>
    public Task<Outcome<DirectPeerResolutionReceipt>> ResolveAsync(ResolveDirectPeerConflict command, DirectPeerPublicIdentity local, Guid root,
        CancellationToken token) => writes.ExecuteAsync<DirectPeerResolutionReceipt>(repository =>
    {
        if (root == Guid.Empty || command.ExpectedRevision <= 0 || !IsDigest(command.ConflictId) || command.ReviewedHeads.IsDefaultOrEmpty ||
            command.ReviewedHeads.Any(head => head is null || head.OriginId == Guid.Empty || head.OperationId == Guid.Empty) ||
            command.ReviewedHeads.Distinct().Count() != command.ReviewedHeads.Length || command.Resolution is not
                (DirectPeerResolution.Keep { Version: not null } or DirectPeerResolution.Merge
                    { Value: { CanonicalValue.IsDefaultOrEmpty: false, CanonicalValue.Length: <= DirectPeerBaselineProtocol.MaximumRowBytes } }))
            return Invalid<DirectPeerResolutionReceipt>("direct-peer-conflict-review-invalid");

        var agreement = repository.Find(command.AgreementId);
        if (agreement is not { HasReciprocalConsent: true } || Endpoint(agreement, local) is null)
            return Unavailable<DirectPeerResolutionReceipt>();

        var digest = ResolutionDigest(command);
        if (repository.ReadAdmissionKind(local.InstanceId, root) is { } priorKind)
        {
            return string.Equals(priorKind, nameof(ResolveDirectPeerConflict), StringComparison.Ordinal) &&
                repository.FindResolution(local.InstanceId, root) is { } prior && prior.AgreementId == command.AgreementId &&
                string.Equals(prior.IntentDigest, digest, StringComparison.Ordinal) ? new Outcome<DirectPeerResolutionReceipt>.Success(prior.Receipt) :
                Conflict<DirectPeerResolutionReceipt>("direct-peer-operation-intent-mismatch");
        }
        if (!agreement.IsActive || repository.ReadBaseline(command.AgreementId) is not { BoundCatalogId: not null, Manifest: { } manifest })
            return Unavailable<DirectPeerResolutionReceipt>();

        var reviewed = OpenConflicts(repository, manifest).FirstOrDefault(item => string.Equals(item.Conflict.Id, command.ConflictId, StringComparison.Ordinal));
        if (reviewed.Conflict is not { } active || active.Revision != command.ExpectedRevision ||
            !DirectPeerRecordProtocol.Ordered(active.Heads.Select(head => head.Id)).SequenceEqual(DirectPeerRecordProtocol.Ordered(command.ReviewedHeads)))
            return Conflict<DirectPeerResolutionReceipt>("direct-peer-conflict-changed");
        var value = command.Resolution switch
        {
            DirectPeerResolution.Keep keep => active.Heads.FirstOrDefault(head => head.Id == keep.Version)?.Value,
            DirectPeerResolution.Merge merge => merge.Value,
            _ => null
        };
        var change = ReadResolutionValue(value, reviewed.Key);
        if (change is null)
            return Invalid<DirectPeerResolutionReceipt>("direct-peer-conflict-value-invalid");
        var committed = AppendInTransaction(repository, command.AgreementId, local, root, change, command.ReviewedHeads);
        if (committed is not Outcome<DirectPeerRecordOperation>.Success { Value: var operation })
            return LibraryBatchHandlers.CopyFailure<DirectPeerRecordOperation, DirectPeerResolutionReceipt>(committed);
        var receipt = new DirectPeerResolutionReceipt(root, operation.Version, null);
        repository.AddResolution(local.InstanceId, new(command.AgreementId, digest, receipt));
        return new Outcome<DirectPeerResolutionReceipt>.Success(receipt);
    }, token);

    private static IEnumerable<(DirectPeerRecordKey Key, DirectPeerConflict Conflict)> OpenConflicts(IDirectPeerRecordRepository repository,
        DirectPeerBaselineManifest manifest)
    {
        foreach (var record in repository.ListConflictCandidates(manifest))
        {
            var heads = KnownVersions(repository, manifest, record).Heads;
            var id = DirectPeerRecordProtocol.ConflictId(manifest.AgreementId, record, heads);
            if (id is not null)
                yield return (record, new(id, 1, ConflictRecordKind(record.Kind), record.RecordId, heads));
        }
    }

    private static DirectPeerRecordKinds ConflictRecordKind(CatalogEntityKind kind) => kind switch
    {
        CatalogEntityKind.Artist or CatalogEntityKind.Album or CatalogEntityKind.Track => DirectPeerRecordKinds.Catalog,
        CatalogEntityKind.Playlist => DirectPeerRecordKinds.Playlist,
        CatalogEntityKind.Favorite => DirectPeerRecordKinds.Favorite,
        CatalogEntityKind.Play => DirectPeerRecordKinds.ListeningHistory,
        _ => throw new InvalidDataException("Unknown direct peer conflict record family.")
    };

    private static CatalogFeedChange? ReadResolutionValue(DirectPeerRecordValue? value, DirectPeerRecordKey key)
    {
        if (value is null || value.CanonicalValue.IsDefaultOrEmpty || value.CanonicalValue.Length > DirectPeerBaselineProtocol.MaximumRowBytes)
            return null;
        try
        {
            var change = JsonSerializer.Deserialize<CatalogFeedChange>(value.CanonicalValue.AsSpan());
            return change is not null && change.Kind == key.Kind && change.RecordId == key.RecordId &&
                value.Tombstone == (change.Operation == CatalogEntityOperation.Delete) ? change : null;
        }
        catch (JsonException) { return null; }
    }

    private static string ResolutionDigest(ResolveDirectPeerConflict command) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        command.AgreementId,
        command.ConflictId,
        command.ExpectedRevision,
        Heads = DirectPeerRecordProtocol.Ordered(command.ReviewedHeads).ToArray(),
        Keep = (command.Resolution as DirectPeerResolution.Keep)?.Version,
        Merge = (command.Resolution as DirectPeerResolution.Merge)?.Value
    })));

    private static bool IsDigest(string? digest) => digest is { Length: 64 } &&
        digest.All(value => char.IsAsciiHexDigit(value) && !char.IsAsciiLetterLower(value));
}
