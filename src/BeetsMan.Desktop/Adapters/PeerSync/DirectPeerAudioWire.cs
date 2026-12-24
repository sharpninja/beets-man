using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Requests the exact authorized catalog version without providing a filesystem path.</summary>
/// <remarks>2026-11-30: Pin audio offers to the reviewed scope for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed record DirectPeerAudioDescribe(Guid AgreementId, string ScopeDigest, Guid TrackId, DirectPeerVersionId Version);

/// <summary>Identifies the next range by content digest, offset and exact length.</summary>
/// <remarks>2026-11-30: Bind resumed audio requests to the original content for TEST-PEERSYNC-001.</remarks>
internal sealed record DirectPeerAudioRead(string Digest, long Offset, int Count);

/// <summary>Encodes a bounded audio range in one direct peer control frame.</summary>
/// <remarks>2026-11-30: Use fixed headers and never transfer local paths for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal static class DirectPeerAudioWire
{
    internal const int ChunkBytes = NativeReplicaMedia.RangeBytes;
    internal const int DescribeLength = 80;
    internal const int OfferLength = 40;
    internal const int ReadLength = 44;
    internal const int RangeHeader = 72;

    internal static ImmutableArray<byte> Encode(DirectPeerAudioDescribe request)
    {
        var bytes = new byte[DescribeLength];
        WriteDigest(bytes, request.ScopeDigest);
        request.TrackId.TryWriteBytes(bytes.AsSpan(32, 16), bigEndian: true, out _);
        request.Version.OriginId.TryWriteBytes(bytes.AsSpan(48, 16), bigEndian: true, out _);
        request.Version.OperationId.TryWriteBytes(bytes.AsSpan(64, 16), bigEndian: true, out _);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static DirectPeerAudioDescribe ReadDescribe(DirectPeerControlFrame frame)
    {
        var bytes = frame.Payload.AsSpan();
        var track = new Guid(bytes.Slice(32, 16), bigEndian: true);
        var origin = new Guid(bytes.Slice(48, 16), bigEndian: true);
        var operation = new Guid(bytes.Slice(64, 16), bigEndian: true);
        if (track == Guid.Empty || origin == Guid.Empty || operation == Guid.Empty)
            throw new InvalidDataException("Invalid direct peer audio track version.");
        return new(frame.ScopeId, Convert.ToHexString(bytes[..32]), track, new(origin, operation));
    }

    internal static ImmutableArray<byte> Encode(DirectPeerAudioContent content)
    {
        var bytes = new byte[OfferLength];
        BinaryPrimitives.WriteInt64BigEndian(bytes, content.Length);
        WriteDigest(bytes.AsSpan(8), content.Digest);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static DirectPeerAudioContent ReadOffer(ImmutableArray<byte> payload)
    {
        var bytes = payload.AsSpan();
        var length = BinaryPrimitives.ReadInt64BigEndian(bytes);
        return length > 0 ? new(length, Convert.ToHexString(bytes[8..])) : throw new InvalidDataException("Invalid direct peer audio length.");
    }

    internal static ImmutableArray<byte> Encode(DirectPeerAudioRead request)
    {
        var bytes = new byte[ReadLength];
        WriteDigest(bytes, request.Digest);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), request.Offset);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(40), request.Count);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static DirectPeerAudioRead ReadRangeRequest(ImmutableArray<byte> payload)
    {
        var bytes = payload.AsSpan();
        return new(Convert.ToHexString(bytes[..32]), BinaryPrimitives.ReadInt64BigEndian(bytes[32..]), BinaryPrimitives.ReadInt32BigEndian(bytes[40..]));
    }

    internal static ImmutableArray<byte> Encode(DirectPeerAudioRange range, string offeredDigest)
    {
        var bytes = new byte[RangeHeader + range.Bytes.Length];
        BinaryPrimitives.WriteInt64BigEndian(bytes, range.Offset);
        WriteDigest(bytes.AsSpan(8, 32), offeredDigest);
        WriteDigest(bytes.AsSpan(40, 32), range.Digest);
        range.Bytes.AsSpan().CopyTo(bytes.AsSpan(RangeHeader));
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static DirectPeerAudioRange ReadRange(ImmutableArray<byte> payload, DirectPeerAudioRead request)
    {
        var bytes = payload.AsSpan();
        var offset = BinaryPrimitives.ReadInt64BigEndian(bytes);
        if (offset != request.Offset || bytes.Length != RangeHeader + request.Count ||
            !Convert.ToHexString(bytes.Slice(8, 32)).Equals(request.Digest, StringComparison.Ordinal))
            throw new InvalidDataException("The direct peer audio range did not match the request.");
        return new(offset, [.. bytes[RangeHeader..]], Convert.ToHexString(bytes.Slice(40, 32)));
    }

    private static void WriteDigest(Span<byte> destination, string digest)
    {
        if (!DirectPeerAudioStage.IsDigest(digest))
            throw new InvalidDataException("Invalid direct peer audio digest.");
        Convert.FromHexString(digest).CopyTo(destination);
    }
}
