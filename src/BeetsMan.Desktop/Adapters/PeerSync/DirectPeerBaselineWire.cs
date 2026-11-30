using System.Buffers.Binary;
using System.Collections.Immutable;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Encodes snapshot identities and bounded fragments without changing the canonical row bytes.</summary>
/// <remarks>2026-11-29: Bound resumable authenticated frames for TEST-PEERSYNC-001 and FR-PEERSYNC-001#ac-library-baseline.</remarks>
internal static class DirectPeerBaselineWire
{
    internal const int PullLength = 52;
    internal const int ManifestLength = 108;
    internal const int ChunkHeader = 12;
    internal const int MaximumChunkFrame = 32 * 1024;
    internal const int MaximumChunkBytes = MaximumChunkFrame - ChunkHeader;

    internal static ImmutableArray<byte> Encode(DirectPeerBaselinePull pull)
    {
        var bytes = new byte[PullLength];
        Convert.FromHexString(pull.ScopeDigest).CopyTo(bytes, 0);
        pull.SnapshotId.GetValueOrDefault().TryWriteBytes(bytes.AsSpan(32, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(48), pull.Offset);
        return [.. bytes];
    }

    internal static DirectPeerBaselinePull ReadPull(DirectPeerControlFrame frame)
    {
        var bytes = frame.Payload.AsSpan();
        var snapshot = new Guid(bytes.Slice(32, 16), bigEndian: true);
        return new(frame.ScopeId, Convert.ToHexString(bytes[..32]), snapshot == Guid.Empty ? null : snapshot,
            BinaryPrimitives.ReadInt32BigEndian(bytes[48..]));
    }

    internal static ImmutableArray<byte> Encode(DirectPeerBaselineManifest manifest)
    {
        var bytes = new byte[ManifestLength];
        manifest.LibraryId.TryWriteBytes(bytes.AsSpan(0, 16), bigEndian: true, out _);
        manifest.SnapshotId.TryWriteBytes(bytes.AsSpan(16, 16), bigEndian: true, out _);
        manifest.SourceId.TryWriteBytes(bytes.AsSpan(32, 16), bigEndian: true, out _);
        manifest.TargetId.TryWriteBytes(bytes.AsSpan(48, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(64), manifest.SourceThroughSequence);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(72), manifest.RowCount);
        Convert.FromHexString(manifest.Digest).CopyTo(bytes, 76);
        return [.. bytes];
    }

    internal static DirectPeerBaselineManifest ReadManifest(Guid scope, ImmutableArray<byte> payload)
    {
        var bytes = payload.AsSpan();
        return new(scope, new(bytes[..16], bigEndian: true), new(bytes.Slice(16, 16), bigEndian: true),
            new(bytes.Slice(32, 16), bigEndian: true), new(bytes.Slice(48, 16), bigEndian: true),
            BinaryPrimitives.ReadInt64BigEndian(bytes[64..]), BinaryPrimitives.ReadInt32BigEndian(bytes[72..]), Convert.ToHexString(bytes[76..]));
    }

    internal static ImmutableArray<byte> WriteChunk(int row, ImmutableArray<byte> payload, int offset)
    {
        var size = Math.Min(MaximumChunkBytes, payload.Length - offset);
        var frame = new byte[ChunkHeader + size];
        BinaryPrimitives.WriteInt32BigEndian(frame, row);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), payload.Length);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8), offset);
        payload.AsSpan(offset, size).CopyTo(frame.AsSpan(ChunkHeader));
        return [.. frame];
    }

    internal static int ValidateChunk(ImmutableArray<byte> frame, int row, int offset, int? expectedSize,
        int maximumBytes = DirectPeerBaselineProtocol.MaximumRowBytes)
    {
        var bytes = frame.AsSpan();
        var size = BinaryPrimitives.ReadInt32BigEndian(bytes[4..]);
        var fragmentSize = bytes.Length - ChunkHeader;
        if (BinaryPrimitives.ReadInt32BigEndian(bytes) != row || BinaryPrimitives.ReadInt32BigEndian(bytes[8..]) != offset ||
            size < 1 || size > maximumBytes || expectedSize is { } pinned && pinned != size ||
            offset > size || fragmentSize > size - offset)
            throw new InvalidDataException("Invalid direct peer baseline row fragment.");
        return size;
    }
}
