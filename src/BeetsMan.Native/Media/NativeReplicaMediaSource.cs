using System.Runtime.InteropServices;
using System.Security.Cryptography;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Contains the full and per-range identities independently measured from one scoped source handle.</summary>
internal sealed record NativeReplicaSourceAudioIdentity(long Length, string Sha256, IReadOnlyList<byte[]> RangeDigests);

/// <summary>Serves only verified ranges from an already approved and open native replica audio file.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume rejects both an outdated source file and bytes changed after admission.</remarks>
internal sealed class NativeReplicaMediaSource(FileStream stream, NativeReplicaMediaFileKey file, NativeReplicaMediaFile content,
    IReadOnlyList<byte[]> chunkHashes) : IDisposable
{
    internal const int ChunkBytes = NativeReplicaMedia.RangeBytes;

    /// <summary>Pins the full source digest and each approved Direct Sync-sized range through a contained regular file handle.</summary>
    internal static async Task<NativeReplicaMediaSource> OpenAsync(string approvedRoot, NativeReplicaMediaFileKey key,
        NativeReplicaMediaFile content, CancellationToken token)
    {
        var file = OpenScoped(approvedRoot, content.RelativePath);
        try
        {
            var identity = await MeasureAsync(file, token).ConfigureAwait(false);
            if (identity.Length != content.Length || !string.Equals(identity.Sha256, content.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("The approved source audio content changed.");
            return new(file, key, content, identity.RangeDigests);
        }
        catch { file.Dispose(); throw; }
    }

    /// <summary>Measures one approved source path through the same contained regular file handle used by Direct Sync.</summary>
    internal static async Task<NativeReplicaSourceAudioIdentity> MeasureAsync(string approvedRoot, string relativePath, CancellationToken token)
    {
        using var file = OpenScoped(approvedRoot, relativePath);
        return await MeasureAsync(file, token).ConfigureAwait(false);
    }

    /// <summary>Reopens one exact registered source range and verifies the immutable digest measured at admission.</summary>
    internal static async Task<NativeReplicaMediaRange> ReadPinnedAsync(string approvedRoot, NativeReplicaMediaFileKey key,
        NativeReplicaMediaFile content, long offset, byte[] expectedDigest, CancellationToken token)
    {
        using var file = OpenScoped(approvedRoot, content.RelativePath);
        var count = (int)Math.Min(content.Length - offset, ChunkBytes);
        return await ReadRangeAsync(file, key, content, offset, count, expectedDigest, token).ConfigureAwait(false);
    }

    /// <summary>Reads a single matched range on the caller's authenticated, serialized transfer.</summary>
    /// <remarks>Agreement consent is enforced by the caller before each request. Range bytes are checked against the original approved content.</remarks>
    internal Task<NativeReplicaMediaRange> ReadAsync(NativeReplicaMediaFileKey key, long offset, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (key != file || offset < 0 || offset >= content.Length || offset % ChunkBytes != 0)
            throw new InvalidDataException("The approved source audio range is invalid.");
        return ReadRangeAsync(stream, file, content, offset, count, chunkHashes[checked((int)(offset / ChunkBytes))], token);
    }

    private static async Task<NativeReplicaMediaRange> ReadRangeAsync(FileStream stream, NativeReplicaMediaFileKey key,
        NativeReplicaMediaFile content, long offset, int count, byte[] expectedDigest, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (offset < 0 || offset >= content.Length || offset % ChunkBytes != 0 ||
            count != Math.Min(content.Length - offset, ChunkBytes) || stream.Length != content.Length)
            throw new InvalidDataException("The approved source audio range is invalid.");
        var buffer = new byte[count];
        // Positional reads use the pinned handle and cannot replay bytes cached by the initial hash.
        for (var read = 0; read < count;)
        {
            var next = await RandomAccess.ReadAsync(stream.SafeFileHandle, buffer.AsMemory(read), offset + read, token).ConfigureAwait(false);
            if (next == 0) throw new InvalidDataException("The approved source audio range became unavailable.");
            read += next;
        }
        var digest = SHA256.HashData(buffer);
        if (!digest.AsSpan().SequenceEqual(expectedDigest))
            throw new InvalidDataException("The approved source audio range changed during transfer.");
        return new(key, offset, ImmutableCollectionsMarshal.AsImmutableArray(buffer), Convert.ToHexString(digest));
    }

    private static FileStream OpenScoped(string approvedRoot, string relativePath)
    {
        using var source = DirectPeerAudioDestination.Open(approvedRoot, relativePath, createDirectories: false);
        return source.OpenExisting() ?? throw new FileNotFoundException("The approved source audio file is unavailable.");
    }

    private static async Task<NativeReplicaSourceAudioIdentity> MeasureAsync(FileStream file, CancellationToken token)
    {
        var length = file.Length;
        if (length <= 0)
            throw new InvalidDataException("The approved source audio file is empty.");
        var chunks = new List<byte[]>();
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkBytes];
        for (var remaining = length; remaining > 0;)
        {
            var count = (int)Math.Min(remaining, buffer.Length);
            await file.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            digest.AppendData(buffer.AsSpan(0, count));
            chunks.Add(SHA256.HashData(buffer.AsSpan(0, count)));
            remaining -= count;
        }
        if (file.Length != length)
            throw new InvalidDataException("The approved source audio length changed.");
        return new(length, Convert.ToHexString(digest.GetHashAndReset()), chunks);
    }

    /// <inheritdoc />
    public void Dispose() => stream.Dispose();
}
