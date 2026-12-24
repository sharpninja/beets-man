using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Addresses the native metadata scope and current complete-replica consent on a Direct channel.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment sends only stable IDs and approved digests for local owners.</remarks>
internal sealed record DirectNativeMediaRequest(string ApprovedScopeDigest, NativeReplicaMediaScope Scope);

/// <summary>Identifies a file in the retained exact media manifest of an admitted native baseline.</summary>
internal sealed record DirectNativeMediaFileRequest(DirectNativeMediaRequest Baseline, string ApprovedManifestDigest, Guid FileId)
{
    internal NativeReplicaMediaFileKey Key => new(Baseline.Scope, ApprovedManifestDigest, FileId);
}

/// <summary>Describes the bounded canonical media manifest byte stream.</summary>
internal sealed record DirectNativeMediaManifestHeader(long Length, string Sha256);

/// <summary>Describes the exact source file independently reverified for this authenticated connection.</summary>
internal sealed record DirectNativeMediaReady(NativeReplicaMediaFileKey File, long Length, string Sha256);

/// <summary>Requests one bounded range of the same approved file and content.</summary>
internal sealed record DirectNativeMediaRead(NativeReplicaMediaFileKey File, string ContentSha256, long Offset, int Count);

/// <summary>Encodes only bounded native media frames and validates their repeated file and manifest identities.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume pins both identities on each resumed offset without sharing absolute paths.</remarks>
internal static class DirectNativeMediaWire
{
    internal const int ManifestPullLength = 160;
    internal const int ManifestHeaderLength = 40;
    internal const int ManifestChunkPrefix = 8;
    internal const int FileOpenLength = 208;
    internal const int FileReadyLength = 88;
    internal const int ReadLength = 92;
    internal const int RangeHeader = 88;
    internal const int ChunkBytes = NativeReplicaMediaSource.ChunkBytes;

    internal static ImmutableArray<byte> WriteManifestPull(DirectNativeMediaRequest request)
    {
        var bytes = new byte[ManifestPullLength];
        WriteScope(bytes, request);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static DirectNativeMediaRequest ReadManifestPull(DirectPeerControlFrame frame) =>
        ReadScope(Exact(frame.Payload, ManifestPullLength), frame.ScopeId);

    internal static ImmutableArray<byte> WriteManifestHeader(DirectNativeMediaManifestHeader offer)
    {
        if (offer.Length <= 0) throw new InvalidDataException("The native media manifest length is invalid.");
        var bytes = new byte[ManifestHeaderLength];
        BinaryPrimitives.WriteInt64BigEndian(bytes, offer.Length);
        WriteDigest(bytes.AsSpan(8), offer.Sha256);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static DirectNativeMediaManifestHeader ReadManifestHeader(ImmutableArray<byte> payload)
    {
        var bytes = Exact(payload, ManifestHeaderLength);
        var length = BinaryPrimitives.ReadInt64BigEndian(bytes);
        if (length <= 0) throw new InvalidDataException("The native media manifest length is invalid.");
        return new(length, Convert.ToHexString(bytes[8..]));
    }

    internal static ImmutableArray<byte> WriteManifestChunk(long offset, ReadOnlySpan<byte> content)
    {
        if (offset < 0 || content.IsEmpty || content.Length > ChunkBytes)
            throw new InvalidDataException("The native media manifest block is invalid.");
        return DirectNativeBaselineWire.WriteChunk(offset, content);
    }

    internal static ReadOnlySpan<byte> ReadManifestChunk(ImmutableArray<byte> payload, long offset, long length)
    {
        if (payload.IsDefault || offset < 0 || offset >= length ||
            payload.Length != ManifestChunkPrefix + Math.Min(ChunkBytes, length - offset) ||
            BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan()) != offset)
            throw new InvalidDataException("The native media manifest block is out of sequence.");
        return payload.AsSpan()[ManifestChunkPrefix..];
    }

    internal static ImmutableArray<byte> WriteFileOpen(DirectNativeMediaFileRequest request)
    {
        var bytes = new byte[FileOpenLength];
        WriteScope(bytes, request.Baseline);
        WriteKey(bytes.AsSpan(ManifestPullLength), request.Key);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static DirectNativeMediaFileRequest ReadFileOpen(DirectPeerControlFrame frame)
    {
        var bytes = Exact(frame.Payload, FileOpenLength);
        var request = ReadScope(bytes[..ManifestPullLength], frame.ScopeId);
        var key = ReadKey(bytes[ManifestPullLength..], request.Scope);
        return new(request, key.ApprovedManifestDigest, key.FileId);
    }

    internal static ImmutableArray<byte> WriteFileReady(DirectNativeMediaReady ready)
    {
        if (ready.Length <= 0) throw new InvalidDataException("The ready native media length is invalid.");
        var bytes = new byte[FileReadyLength];
        WriteKey(bytes, ready.File);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(48), ready.Length);
        WriteDigest(bytes.AsSpan(56), ready.Sha256);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static DirectNativeMediaReady ReadFileReady(ImmutableArray<byte> payload, NativeReplicaMediaScope scope)
    {
        var bytes = Exact(payload, FileReadyLength);
        var length = BinaryPrimitives.ReadInt64BigEndian(bytes[48..]);
        if (length <= 0) throw new InvalidDataException("The ready native media length is invalid.");
        return new(ReadKey(bytes, scope), length, Convert.ToHexString(bytes[56..]));
    }

    internal static ImmutableArray<byte> WriteRead(DirectNativeMediaRead request)
    {
        if (!ValidRange(request.Offset, request.Count)) throw new InvalidDataException("The native media read bounds are invalid.");
        var bytes = new byte[ReadLength];
        WriteKey(bytes, request.File);
        WriteDigest(bytes.AsSpan(48), request.ContentSha256);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(80), request.Offset);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(88), request.Count);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static DirectNativeMediaRead ReadRequest(ImmutableArray<byte> payload, NativeReplicaMediaScope scope)
    {
        var bytes = Exact(payload, ReadLength);
        var offset = BinaryPrimitives.ReadInt64BigEndian(bytes[80..]);
        var count = BinaryPrimitives.ReadInt32BigEndian(bytes[88..]);
        if (!ValidRange(offset, count)) throw new InvalidDataException("The native media read bounds are invalid.");
        return new(ReadKey(bytes, scope), Convert.ToHexString(bytes.Slice(48, 32)), offset, count);
    }

    internal static ImmutableArray<byte> WriteRange(NativeReplicaMediaRange range)
    {
        if (range.Bytes.IsDefault || !ValidRange(range.Offset, range.Bytes.Length))
            throw new InvalidDataException("The native media range is invalid.");
        var bytes = new byte[RangeHeader + range.Bytes.Length];
        WriteKey(bytes, range.File);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(48), range.Offset);
        WriteDigest(bytes.AsSpan(56), range.Sha256);
        range.Bytes.AsSpan().CopyTo(bytes.AsSpan(RangeHeader));
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    internal static NativeReplicaMediaRange ReadRange(ImmutableArray<byte> payload, DirectNativeMediaRead expected)
    {
        if (!ValidRange(expected.Offset, expected.Count)) throw new InvalidDataException("The expected native media range is invalid.");
        var bytes = Exact(payload, RangeHeader + expected.Count);
        if (ReadKey(bytes, expected.File.Scope) != expected.File || BinaryPrimitives.ReadInt64BigEndian(bytes[48..]) != expected.Offset)
            throw new InvalidDataException("The native media range does not match its approved request.");
        return new(expected.File, expected.Offset, [.. bytes[RangeHeader..]], Convert.ToHexString(bytes.Slice(56, 32)));
    }

    private static void WriteScope(Span<byte> bytes, DirectNativeMediaRequest request)
    {
        var key = request.Scope.Baseline;
        if (key.AgreementId == Guid.Empty) throw new InvalidDataException("The native media agreement is missing.");
        WriteDigest(bytes, request.ApprovedScopeDigest);
        WriteId(bytes[32..], key.LibraryId);
        WriteId(bytes[48..], key.OriginInstanceId);
        WriteId(bytes[64..], key.OperationId);
        WriteId(bytes[80..], request.Scope.LocalCatalogId);
        WriteDigest(bytes[96..], request.Scope.SourceManifestDigest);
        WriteDigest(bytes[128..], request.Scope.MetadataApprovalDigest);
    }

    private static DirectNativeMediaRequest ReadScope(ReadOnlySpan<byte> bytes, Guid agreement)
    {
        if (agreement == Guid.Empty) throw new InvalidDataException("The native media agreement is missing.");
        var baseline = new NativeReplicaOperationKey(ReadId(bytes[32..]), agreement, ReadId(bytes[48..]), ReadId(bytes[64..]));
        return new(Convert.ToHexString(bytes[..32]), new NativeReplicaMediaScope(baseline, ReadId(bytes[80..]),
            Convert.ToHexString(bytes.Slice(96, 32)), Convert.ToHexString(bytes.Slice(128, 32))));
    }

    private static void WriteKey(Span<byte> bytes, NativeReplicaMediaFileKey key)
    {
        WriteId(bytes, key.FileId);
        WriteDigest(bytes[16..], key.ApprovedManifestDigest);
    }

    private static NativeReplicaMediaFileKey ReadKey(ReadOnlySpan<byte> bytes, NativeReplicaMediaScope scope) =>
        new(scope, Convert.ToHexString(bytes.Slice(16, 32)), ReadId(bytes));

    private static void WriteDigest(Span<byte> bytes, string digest)
    {
        if (!NativeReplicaMedia.IsDigest(digest)) throw new InvalidDataException("A native media digest is invalid.");
        Convert.FromHexString(digest).CopyTo(bytes);
    }

    private static void WriteId(Span<byte> bytes, Guid id)
    {
        if (id == Guid.Empty || !id.TryWriteBytes(bytes, bigEndian: true, out _))
            throw new InvalidDataException("A native media identity is missing.");
    }

    private static Guid ReadId(ReadOnlySpan<byte> bytes)
    {
        var id = new Guid(bytes[..16], bigEndian: true);
        return id != Guid.Empty ? id : throw new InvalidDataException("A native media identity is missing.");
    }

    private static ReadOnlySpan<byte> Exact(ImmutableArray<byte> payload, int length) =>
        !payload.IsDefault && payload.Length == length ? payload.AsSpan() : throw new InvalidDataException("The native media frame length is invalid.");

    private static bool ValidRange(long offset, int count) => offset >= 0 && offset % ChunkBytes == 0 && count is > 0 and <= ChunkBytes;
}
