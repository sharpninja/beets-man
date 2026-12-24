using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Frames a complete native metadata snapshot over the authenticated Direct channel.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume binds the original snapshot, exact byte position and whole-manifest SHA-256.</remarks>
internal static class DirectNativeBaselineWire
{
    internal const int PullLength = 56;
    internal const int HeaderLength = 56;
    internal const int ReceiptLength = 80;
    internal const int ChunkPrefix = 8;
    internal const int ChunkBytes = DirectPeerBaselineWire.MaximumChunkBytes;

    internal static ImmutableArray<byte> WritePull(DirectNativeBaselinePull pull)
    {
        var bytes = new byte[PullLength];
        pull.SnapshotId.TryWriteBytes(bytes.AsSpan(0, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(16), pull.Offset);
        Convert.FromHexString(pull.ScopeDigest).CopyTo(bytes, 24);
        return [.. bytes];
    }

    internal static DirectNativeBaselinePull ReadPull(DirectPeerControlFrame frame)
    {
        var bytes = frame.Payload.AsSpan();
        return new(frame.ScopeId, Convert.ToHexString(bytes.Slice(24, SHA256.HashSizeInBytes)), new(bytes[..16], bigEndian: true),
            BinaryPrimitives.ReadInt64BigEndian(bytes[16..]));
    }

    internal static ImmutableArray<byte> WriteHeader(DirectNativeBaselineHeader header)
    {
        var bytes = new byte[HeaderLength];
        header.SnapshotId.TryWriteBytes(bytes.AsSpan(0, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(16), header.Length);
        Convert.FromHexString(header.Sha256).CopyTo(bytes, 24);
        return [.. bytes];
    }

    internal static DirectNativeBaselineHeader ReadHeader(ImmutableArray<byte> payload)
    {
        var bytes = payload.AsSpan();
        return new(new(bytes[..16], bigEndian: true), BinaryPrimitives.ReadInt64BigEndian(bytes[16..]), Convert.ToHexString(bytes[24..]));
    }

    internal static ImmutableArray<byte> WriteChunk(long offset, ReadOnlySpan<byte> payload)
    {
        var bytes = new byte[ChunkPrefix + payload.Length];
        BinaryPrimitives.WriteInt64BigEndian(bytes, offset);
        payload.CopyTo(bytes.AsSpan(ChunkPrefix));
        return [.. bytes];
    }

    internal static bool IsExpectedChunk(ImmutableArray<byte> payload, long offset, long through)
    {
        var length = payload.Length - ChunkPrefix;
        return length is > 0 and <= ChunkBytes && length <= through - offset &&
            BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan()) == offset;
    }

    internal static ImmutableArray<byte> WriteReceipt(string manifestDigest, Guid localCatalogId, string approvalDigest)
    {
        var bytes = new byte[ReceiptLength];
        Convert.FromHexString(manifestDigest).CopyTo(bytes, 0);
        localCatalogId.TryWriteBytes(bytes.AsSpan(32, 16), bigEndian: true, out _);
        Convert.FromHexString(approvalDigest).CopyTo(bytes, 48);
        return [.. bytes];
    }

    internal static DirectNativePeerBaselineReceipt ReadReceipt(ImmutableArray<byte> payload)
    {
        var bytes = payload.AsSpan();
        return new(Convert.ToHexString(bytes[..32]), new(bytes.Slice(32, 16), bigEndian: true), Convert.ToHexString(bytes[48..]));
    }
}

/// <summary>Identifies the complete pinned manifest independently of the recipient's progress.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume protects resumed bytes from a changed snapshot.</remarks>
internal sealed record DirectNativeBaselineHeader(Guid SnapshotId, long Length, string Sha256);

/// <summary>Binds the receiver's verified native owner and approval to a particular source manifest.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume pins the independent native publication receipt before audio transfer.</remarks>
internal sealed record DirectNativePeerBaselineReceipt(string ManifestDigest, Guid LocalCatalogId, string ApprovalDigest);
