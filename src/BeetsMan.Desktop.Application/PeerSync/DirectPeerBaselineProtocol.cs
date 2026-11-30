using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Pins the authorized baseline's identity, source cursor, size and contents.</summary>
/// <remarks>2026-11-29: Define the immutable transfer scope for FR-PEERSYNC-001#ac-library-baseline.</remarks>
public sealed record DirectPeerBaselineManifest(Guid AgreementId, Guid LibraryId, Guid SnapshotId, Guid SourceId, Guid TargetId,
    long SourceThroughSequence, int RowCount, string Digest);

/// <summary>Receives exact bytes for a contiguous interval of the pinned snapshot.</summary>
/// <remarks>2026-11-29: Scope resumable baseline pages for FR-PEERSYNC-001#ac-library-baseline.</remarks>
public sealed record DirectPeerBaselinePage(DirectPeerBaselineManifest Manifest, int Offset, ImmutableArray<ImmutableArray<byte>> Rows);

/// <summary>Defines the validated row representation and deterministic digest of a direct peer baseline.</summary>
/// <remarks>2026-11-29: Commit canonical record scope, exact bytes and source cursor for FR-PEERSYNC-001#ac-library-baseline.</remarks>
public static class DirectPeerBaselineProtocol
{
    /// <summary>Leaves BSON metadata room below LiteDB's 16,683,050-byte document limit.</summary>
    public const int MaximumRowBytes = 16_682_538;

    /// <summary>Checks the scope shape and representation of the SHA-256 manifest digest.</summary>
    public static bool IsValid(DirectPeerBaselineManifest manifest) => manifest.AgreementId != Guid.Empty && manifest.LibraryId != Guid.Empty &&
        manifest.SnapshotId != Guid.Empty && manifest.SourceId != Guid.Empty && manifest.TargetId != Guid.Empty &&
        manifest.SourceId != manifest.TargetId && manifest.SourceThroughSequence >= 0 && manifest.RowCount >= 0 &&
        manifest.Digest is { Length: 64 } && manifest.Digest.All(value => char.IsAsciiHexDigit(value) && !char.IsAsciiLetterLower(value));

    /// <summary>Bounds the row count and validates the staged interval independently of transport frame size.</summary>
    public static bool IsValid(DirectPeerBaselinePage page) => page.Manifest is { } manifest && IsValid(manifest) &&
        page.Offset >= 0 && page.Offset <= manifest.RowCount && !page.Rows.IsDefault && page.Rows.Length <= CatalogFeedProtocol.MaximumPageSize &&
        page.Rows.Length <= manifest.RowCount - page.Offset && (!page.Rows.IsEmpty || page.Offset == manifest.RowCount) &&
        page.Rows.All(row => !row.IsDefaultOrEmpty && row.Length <= MaximumRowBytes);

    /// <summary>Decodes and validates one live entity against the library and permitted record families.</summary>
    public static CatalogSnapshotRecord? Decode(DirectPeerBaselineManifest manifest, DirectPeerRecordKinds allowed, ImmutableArray<byte> payload)
    {
        if (payload.IsDefaultOrEmpty || payload.Length > MaximumRowBytes)
            return null;
        try
        {
            var row = JsonSerializer.Deserialize<CatalogSnapshotRecord>(payload.AsSpan());
            if (row?.Change is not { Operation: CatalogEntityOperation.Upsert } change || !Allowed(change.Kind, allowed))
                return null;
            return CatalogSnapshotProtocol.IsValid(new(manifest.LibraryId, manifest.TargetId, manifest.SnapshotId, long.MaxValue,
                1, 0, [row])) ? row : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Hashes the immutable scope and length-prefixed exact row bytes in their verified order.</summary>
    public static string Digest(DirectPeerBaselineManifest manifest, IEnumerable<ImmutableArray<byte>> rows)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("BeetsMan.DirectPeer.Baseline.v1"u8);
        Span<byte> field = stackalloc byte[16];
        foreach (var id in new[] { manifest.AgreementId, manifest.LibraryId, manifest.SnapshotId, manifest.SourceId, manifest.TargetId })
        {
            id.TryWriteBytes(field, bigEndian: true, out _);
            hash.AppendData(field);
        }
        BinaryPrimitives.WriteInt64BigEndian(field, manifest.SourceThroughSequence);
        BinaryPrimitives.WriteInt32BigEndian(field[8..], manifest.RowCount);
        hash.AppendData(field[..12]);
        foreach (var row in rows)
        {
            BinaryPrimitives.WriteInt32BigEndian(field, row.Length);
            hash.AppendData(field[..4]);
            hash.AppendData(row.AsSpan());
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Checks that the record family belongs to the selected agreement kinds.</summary>
    public static bool Allowed(CatalogEntityKind kind, DirectPeerRecordKinds scope) => kind switch
    {
        CatalogEntityKind.Artist or CatalogEntityKind.Album or CatalogEntityKind.Track => scope.HasFlag(DirectPeerRecordKinds.Catalog),
        CatalogEntityKind.Playlist => scope.HasFlag(DirectPeerRecordKinds.Playlist),
        CatalogEntityKind.Favorite => scope.HasFlag(DirectPeerRecordKinds.Favorite),
        CatalogEntityKind.Play => scope.HasFlag(DirectPeerRecordKinds.ListeningHistory),
        _ => false
    };
}
