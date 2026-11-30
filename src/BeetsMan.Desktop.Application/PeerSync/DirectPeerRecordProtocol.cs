using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Addresses one stable record within an agreement, including the distinct artist, album, and track families.</summary>
/// <remarks>2026-11-29: Define common record identity for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerRecordKey(CatalogEntityKind Kind, Guid RecordId);

/// <summary>Retains the exact origin, parent editions, and contents of one committed change.</summary>
/// <remarks>2026-11-29: Scope ordered direct operations for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerRecordOperation(Guid AgreementId, Guid LibraryId, Guid SnapshotId, Guid RootOperationId, DirectPeerVersionId Version,
    long Sequence, DirectPeerRecordKey Record, ImmutableArray<DirectPeerVersionId> Parents, bool Tombstone, ImmutableArray<byte> Payload, string PayloadDigest);

/// <summary>Records the durable result of receiving one origin operation.</summary>
/// <remarks>2026-11-29: Commit replay effects with their checkpoints for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerRecordReceipt(Guid AgreementId, Guid LibraryId, Guid SnapshotId, DirectPeerVersionId Version, DirectPeerRecordKey Record,
    long Sequence, string PayloadDigest, string? ConflictId);

/// <summary>Contains the current immutable lineage heads and any retained conflict identifier.</summary>
/// <remarks>2026-11-29: Return competing values for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerRecordHeads(ImmutableArray<DirectPeerVersion> Versions, string? ConflictId);

/// <summary>Contains a page of locally authored operations under one pinned upper sequence.</summary>
/// <remarks>2026-11-29: Bound resumed delivery for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record DirectPeerRecordPage(long AfterSequence, long UpperSequence, ImmutableArray<DirectPeerRecordOperation> Operations);

/// <summary>Defines deterministic scope, ancestry, and replay digests for direct record effects.</summary>
/// <remarks>2026-11-29: Keep replay, baseline parents and conflict identity stable on both peers for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
public static class DirectPeerRecordProtocol
{
    /// <summary>Creates one stable child version for a local command, including a command that changes multiple records.</summary>
    public static DirectPeerRecordOperation Create(DirectPeerBaselineManifest manifest, Guid origin, Guid rootOperation, long sequence,
        CatalogFeedChange change, ImmutableArray<DirectPeerVersionId> parents)
    {
        var key = new DirectPeerRecordKey(change.Kind, change.RecordId);
        var version = new DirectPeerVersionId(origin, DeriveVersion("BeetsMan.DirectPeer.Record.v1", rootOperation, key));
        var operation = new DirectPeerRecordOperation(manifest.AgreementId, manifest.LibraryId, manifest.SnapshotId, rootOperation, version,
            sequence, key, [.. Ordered(parents)], change.Operation == CatalogEntityOperation.Delete,
            [.. JsonSerializer.SerializeToUtf8Bytes(change)], string.Empty);
        return operation with { PayloadDigest = Digest(operation) };
    }

    /// <summary>Uses the captured source identity and snapshot as the parent of the first edit to a baseline record.</summary>
    public static DirectPeerVersion BaselineVersion(DirectPeerBaselineManifest manifest, CatalogFeedChange change) =>
        new(new(manifest.SourceId, DeriveVersion("BeetsMan.DirectPeer.BaselineRecord.v1", manifest.SnapshotId, new(change.Kind, change.RecordId))),
            new(false, [.. JsonSerializer.SerializeToUtf8Bytes(change)]));

    /// <summary>Reconstructs the immutable value carried by an operation.</summary>
    public static DirectPeerVersion AsVersion(DirectPeerRecordOperation operation) => new(operation.Version, new(operation.Tombstone, operation.Payload));

    /// <summary>Checks that the operation, payload, parents, and digest are in the exact agreed scope.</summary>
    public static CatalogFeedChange? Validate(DirectPeerRecordOperation operation, DirectPeerBaselineManifest manifest, DirectPeerRecordKinds kinds)
    {
        if (operation.AgreementId != manifest.AgreementId || operation.LibraryId != manifest.LibraryId || operation.SnapshotId != manifest.SnapshotId ||
            operation.RootOperationId == Guid.Empty || operation.Version is not { } version || version.OriginId == Guid.Empty ||
            operation.Record is not { } record || record.RecordId == Guid.Empty || !DirectPeerBaselineProtocol.Allowed(record.Kind, kinds) ||
            version.OperationId != DeriveVersion("BeetsMan.DirectPeer.Record.v1", operation.RootOperationId, record) || operation.Sequence <= 0 ||
            operation.Parents.IsDefault || operation.Parents.Any(parent => parent is null || parent.OriginId == Guid.Empty || parent.OperationId == Guid.Empty ||
                parent == version) || operation.Parents.Distinct().Count() != operation.Parents.Length || operation.Payload.IsDefaultOrEmpty ||
            operation.Payload.Length > DirectPeerBaselineProtocol.MaximumRowBytes || !string.Equals(Digest(operation), operation.PayloadDigest, StringComparison.Ordinal))
            return null;

        try
        {
            var change = JsonSerializer.Deserialize<CatalogFeedChange>(operation.Payload.AsSpan());
            if (change is null || change.RecordId != record.RecordId || change.Kind != record.Kind ||
                change.Entity is ReplicaTrack { Rating: < 1 or > 5 })
                return null;
            if (operation.Tombstone)
                return change is { Operation: CatalogEntityOperation.Delete, Entity: null } && record.Kind != CatalogEntityKind.Play ? change : null;
            return change.Operation == CatalogEntityOperation.Upsert && CatalogSnapshotProtocol.IsValid(new(manifest.LibraryId, manifest.TargetId,
                manifest.SnapshotId, 1, 1, 0, [new(1, change)])) ? change : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Returns a conflict identity shared by both instances for the same exact competing heads.</summary>
    /// <remarks>2026-11-30: Coalesce identical artist editions created by compatible offline edits for FR-PEERSYNC-001#ac-committed-records.</remarks>
    public static string? ConflictId(Guid agreement, DirectPeerRecordKey record, ImmutableArray<DirectPeerVersion> heads)
    {
        if (heads.Length < 2 || record.Kind is CatalogEntityKind.Play or CatalogEntityKind.Artist && heads.Skip(1).All(value =>
            value.Value.CanonicalValue.AsSpan().SequenceEqual(heads[0].Value.CanonicalValue.AsSpan())))
            return null;
        using var hash = Start("BeetsMan.DirectPeer.Conflict.v1");
        Write(hash, agreement);
        Write(hash, (long)record.Kind);
        Write(hash, record.RecordId);
        Write(hash, Ordered(heads.Select(head => head.Id)));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Sorts the exact parent set independently of arrival order.</summary>
    public static IOrderedEnumerable<DirectPeerVersionId> Ordered(IEnumerable<DirectPeerVersionId> versions) =>
        versions.OrderBy(version => version.OriginId).ThenBy(version => version.OperationId);

    private static string Digest(DirectPeerRecordOperation operation)
    {
        using var hash = Start("BeetsMan.DirectPeer.Operation.v1");
        Write(hash, operation.AgreementId);
        Write(hash, operation.LibraryId);
        Write(hash, operation.SnapshotId);
        Write(hash, operation.RootOperationId);
        Write(hash, operation.Version.OriginId);
        Write(hash, operation.Version.OperationId);
        Write(hash, operation.Sequence);
        Write(hash, (long)operation.Record.Kind);
        Write(hash, operation.Record.RecordId);
        Write(hash, operation.Parents.Length);
        Write(hash, Ordered(operation.Parents));
        Write(hash, operation.Tombstone ? 1 : 0);
        Write(hash, operation.Payload.Length);
        hash.AppendData(operation.Payload.AsSpan());
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static Guid DeriveVersion(string domain, Guid operation, DirectPeerRecordKey record)
    {
        using var hash = Start(domain);
        Write(hash, operation);
        Write(hash, (long)record.Kind);
        Write(hash, record.RecordId);
        return new(hash.GetHashAndReset().AsSpan(0, 16), bigEndian: true);
    }

    private static IncrementalHash Start(string domain)
    {
        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(System.Text.Encoding.UTF8.GetBytes(domain));
        return hash;
    }

    private static void Write(IncrementalHash hash, Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        hash.AppendData(bytes);
    }

    private static void Write(IncrementalHash hash, long number)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, number);
        hash.AppendData(bytes);
    }

    private static void Write(IncrementalHash hash, IEnumerable<DirectPeerVersionId> versions)
    {
        foreach (var version in versions)
        {
            Write(hash, version.OriginId);
            Write(hash, version.OperationId);
        }
    }
}
