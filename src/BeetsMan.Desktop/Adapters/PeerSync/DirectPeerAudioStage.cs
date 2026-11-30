using System.Collections.Immutable;
using System.Security.Cryptography;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Identifies immutable audio bytes and their declared length.</summary>
/// <remarks>2026-11-30: Pin the accepted content for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed record DirectPeerAudioContent(long Length, string Digest);

/// <summary>Records the received prefix that can survive a transfer interruption.</summary>
/// <remarks>2026-11-30: Preserve a verified resume offset and prefix digest for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed record DirectPeerAudioOffset(long VerifiedBytes, string PrefixDigest)
{
    /// <summary>Starts a transfer before any bytes have been received.</summary>
    internal static DirectPeerAudioOffset Empty { get; } = new(0, Convert.ToHexString(SHA256.HashData([])));
}

/// <summary>Holds one contiguous, individually verified range from the authenticated source.</summary>
/// <remarks>2026-11-30: Verify both range identity and accumulated content for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed record DirectPeerAudioRange(long Offset, ImmutableArray<byte> Bytes, string Digest);

/// <summary>Checks and appends audio ranges to an exclusively opened private staging file.</summary>
/// <remarks>2026-11-30: Flush bytes before returning a durable checkpoint and verify the retained prefix before resuming FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed class DirectPeerAudioStage : IDisposable
{
    internal const int MaximumRangeBytes = 1024 * 1024;
    private readonly FileStream file;
    private readonly DirectPeerAudioContent content;
    private readonly IncrementalHash hash;
    private bool requiresReopen;

    /// <summary>Gets the last verified prefix. The caller persists it after a successful append.</summary>
    internal DirectPeerAudioOffset Offset { get; private set; }

    /// <summary>Gets whether this file contains the exact complete content from the accepted offer.</summary>
    internal bool IsComplete => Offset.VerifiedBytes == content.Length;

    private DirectPeerAudioStage(FileStream file, DirectPeerAudioContent content, IncrementalHash hash, DirectPeerAudioOffset offset)
    {
        this.file = file;
        this.content = content;
        this.hash = hash;
        Offset = offset;
    }

    /// <summary>Verifies the saved prefix and discards only bytes beyond the durable offset.</summary>
    /// <remarks>The caller retains ownership of the file and serializes operations on the returned stage.</remarks>
    /// <exception cref="InvalidDataException">The offer or checkpoint is invalid, or the retained bytes failed verification.</exception>
    internal static async Task<DirectPeerAudioStage> OpenAsync(FileStream file, DirectPeerAudioContent content, DirectPeerAudioOffset checkpoint,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!file.CanRead || !file.CanWrite || !file.CanSeek || content.Length <= 0 || !IsDigest(content.Digest) ||
            checkpoint.VerifiedBytes < 0 || checkpoint.VerifiedBytes > content.Length || !IsDigest(checkpoint.PrefixDigest) ||
            checkpoint.VerifiedBytes > file.Length)
            throw new InvalidDataException("Invalid direct peer audio checkpoint.");

        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            file.Position = 0;
            var buffer = new byte[64 * 1024];
            var remaining = checkpoint.VerifiedBytes;
            while (remaining > 0)
            {
                var count = (int)Math.Min(remaining, buffer.Length);
                await file.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                hash.AppendData(buffer.AsSpan(0, count));
                remaining -= count;
            }
            var retained = CurrentDigest(hash);
            if (!retained.Equals(checkpoint.PrefixDigest, StringComparison.Ordinal) ||
                checkpoint.VerifiedBytes == content.Length && !retained.Equals(content.Digest, StringComparison.Ordinal))
                throw new InvalidDataException("The retained direct peer audio prefix does not match its checkpoint.");

            token.ThrowIfCancellationRequested();
            if (file.Length != checkpoint.VerifiedBytes)
            {
                file.SetLength(checkpoint.VerifiedBytes);
                file.Flush(flushToDisk: true);
            }
            return new(file, content, hash, checkpoint);
        }
        catch
        {
            hash.Dispose();
            throw;
        }
    }

    /// <summary>Validates one range, flushes its exact bytes, and returns the next checkpoint.</summary>
    /// <exception cref="InvalidDataException">The range is malformed or differs from the accepted content.</exception>
    internal async Task<DirectPeerAudioOffset> AppendAsync(DirectPeerAudioRange range, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (requiresReopen || file.Length != Offset.VerifiedBytes)
            throw new InvalidOperationException("Reopen the direct peer audio stage from its durable checkpoint.");
        if (range.Offset != Offset.VerifiedBytes || range.Bytes.IsDefaultOrEmpty || range.Bytes.Length > MaximumRangeBytes ||
            range.Bytes.Length > content.Length - range.Offset ||
            !Convert.ToHexString(SHA256.HashData(range.Bytes.AsSpan())).Equals(range.Digest, StringComparison.Ordinal))
            throw new InvalidDataException("Invalid direct peer audio range.");

        requiresReopen = true;
        hash.AppendData(range.Bytes.AsSpan());
        var verified = new DirectPeerAudioOffset(range.Offset + range.Bytes.Length, CurrentDigest(hash));
        if (verified.VerifiedBytes == content.Length && !verified.PrefixDigest.Equals(content.Digest, StringComparison.Ordinal))
            throw new InvalidDataException("The complete direct peer audio digest does not match its offer.");

        file.Position = Offset.VerifiedBytes;
        await file.WriteAsync(range.Bytes.AsMemory(), token).ConfigureAwait(false);
        file.Flush(flushToDisk: true);
        Offset = verified;
        requiresReopen = false;
        return verified;
    }

    /// <inheritdoc />
    public void Dispose() => hash.Dispose();

    private static string CurrentDigest(IncrementalHash hash) => Convert.ToHexString(hash.GetCurrentHash());

    internal static bool IsDigest(string? value) => value is not null && value.Length == 2 * SHA256.HashSizeInBytes &&
        value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');
}
