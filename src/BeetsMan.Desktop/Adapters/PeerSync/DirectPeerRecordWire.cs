using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Encodes versioned operation pages with fixed scope fields and bounded original bytes.</summary>
/// <remarks>2026-11-29: Define resumable LAN envelopes for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal static class DirectPeerRecordWire
{
    internal const int PullLength = 68;
    internal const int PageLength = 36;
    internal const int AcknowledgmentLength = 24;
    private const int OperationHeader = 145;
    private const int MaximumParentBytes = 32 * 1024;
    internal const int MaximumOperationBytes = DirectPeerBaselineProtocol.MaximumRowBytes + OperationHeader + MaximumParentBytes;

    internal static ImmutableArray<byte> Encode(DirectPeerRecordPull pull)
    {
        var bytes = new byte[PullLength];
        Convert.FromHexString(pull.ScopeDigest).CopyTo(bytes, 0);
        WriteId(bytes, 32, pull.SnapshotId);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(48), pull.AfterSequence);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(56), pull.UpperSequence ?? -1);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(64), pull.Limit);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static DirectPeerRecordPull ReadPull(DirectPeerControlFrame frame)
    {
        var bytes = frame.Payload.AsSpan();
        var upper = BinaryPrimitives.ReadInt64BigEndian(bytes[56..]);
        return new(frame.ScopeId, Convert.ToHexString(bytes[..32]), ReadId(bytes, 32), BinaryPrimitives.ReadInt64BigEndian(bytes[48..]),
            upper == -1 ? null : upper, BinaryPrimitives.ReadInt32BigEndian(bytes[64..]));
    }

    internal static ImmutableArray<byte> EncodePage(Guid snapshot, DirectPeerRecordPage page)
    {
        var bytes = new byte[PageLength];
        WriteId(bytes, 0, snapshot);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(16), page.AfterSequence);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), page.UpperSequence);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(32), page.Operations.Length);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static (long Upper, int Count) ReadPage(ImmutableArray<byte> payload, DirectPeerRecordPull pull)
    {
        var bytes = payload.AsSpan();
        var after = BinaryPrimitives.ReadInt64BigEndian(bytes[16..]);
        var upper = BinaryPrimitives.ReadInt64BigEndian(bytes[24..]);
        var count = BinaryPrimitives.ReadInt32BigEndian(bytes[32..]);
        if (ReadId(bytes, 0) != pull.SnapshotId || after != pull.AfterSequence || upper < after ||
            pull.UpperSequence.HasValue && pull.UpperSequence.Value != upper || count != Math.Min(pull.Limit, upper - after))
            throw new InvalidDataException("Direct peer operation page did not match its requested scope and interval.");
        return (upper, count);
    }

    internal static ImmutableArray<byte> EncodeAcknowledgment(Guid snapshot, long through)
    {
        var bytes = new byte[AcknowledgmentLength];
        WriteId(bytes, 0, snapshot);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(16), through);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static bool MatchesAcknowledgment(ImmutableArray<byte> payload, Guid snapshot, long through) =>
        ReadId(payload.AsSpan(), 0) == snapshot && BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan()[16..]) == through;

    internal static ImmutableArray<byte> EncodeOperation(DirectPeerRecordOperation operation)
    {
        var parentBytes = checked(operation.Parents.Length * 32);
        if (parentBytes > MaximumParentBytes || operation.Payload.Length > DirectPeerBaselineProtocol.MaximumRowBytes)
            throw new InvalidDataException("Direct peer operation exceeds the supported row size.");
        var bytes = new byte[OperationHeader + parentBytes + operation.Payload.Length];
        WriteId(bytes, 0, operation.LibraryId);
        WriteId(bytes, 16, operation.SnapshotId);
        WriteId(bytes, 32, operation.RootOperationId);
        WriteId(bytes, 48, operation.Version.OriginId);
        WriteId(bytes, 64, operation.Version.OperationId);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(80), operation.Sequence);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(88), (int)operation.Record.Kind);
        WriteId(bytes, 92, operation.Record.RecordId);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(108), operation.Parents.Length);
        bytes[112] = operation.Tombstone ? (byte)1 : (byte)0;
        Convert.FromHexString(operation.PayloadDigest).CopyTo(bytes, 113);
        var offset = OperationHeader;
        foreach (var parent in operation.Parents)
        {
            WriteId(bytes, offset, parent.OriginId);
            WriteId(bytes, offset + 16, parent.OperationId);
            offset += 32;
        }
        operation.Payload.AsSpan().CopyTo(bytes.AsSpan(offset));
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static DirectPeerRecordOperation ReadOperation(Guid agreement, ImmutableArray<byte> payload)
    {
        var bytes = payload.AsSpan();
        if (bytes.Length <= OperationHeader || bytes[112] > 1)
            throw new InvalidDataException("Malformed direct peer operation header.");
        var count = BinaryPrimitives.ReadInt32BigEndian(bytes[108..]);
        if (count < 0 || count > MaximumParentBytes / 32 || count > (bytes.Length - OperationHeader - 1) / 32)
            throw new InvalidDataException("Malformed direct peer operation parents.");
        var parents = ImmutableArray.CreateBuilder<DirectPeerVersionId>(count);
        var offset = OperationHeader;
        for (var index = 0; index < count; index++)
        {
            parents.Add(new(ReadId(bytes, offset), ReadId(bytes, offset + 16)));
            offset += 32;
        }
        return new(agreement, ReadId(bytes, 0), ReadId(bytes, 16), ReadId(bytes, 32), new(ReadId(bytes, 48), ReadId(bytes, 64)),
            BinaryPrimitives.ReadInt64BigEndian(bytes[80..]), new((CatalogEntityKind)BinaryPrimitives.ReadInt32BigEndian(bytes[88..]), ReadId(bytes, 92)),
            parents.MoveToImmutable(), bytes[112] == 1, [.. bytes[offset..]], Convert.ToHexString(bytes.Slice(113, 32)));
    }

    private static void WriteId(Span<byte> bytes, int offset, Guid id) => id.TryWriteBytes(bytes.Slice(offset, 16), bigEndian: true, out _);
    private static Guid ReadId(ReadOnlySpan<byte> bytes, int offset) => new(bytes.Slice(offset, 16), bigEndian: true);
}
