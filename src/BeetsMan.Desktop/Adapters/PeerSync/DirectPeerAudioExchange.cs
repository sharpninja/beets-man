using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Captures the approved receiving scope and the stable local transfer identity.</summary>
/// <remarks>2026-11-30: Keep the relative path and receiving root local for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed record DirectPeerAudioPull(DirectPeerAudioDescribe Describe, Guid TransferId, Guid LibraryId, Guid ReceivingRootId, string RelativePath)
{
    internal DirectPeerIncomingAudio Bind(Guid source, DirectPeerAudioContent content) =>
        new(Describe.AgreementId, TransferId, LibraryId, source, Describe.TrackId, Describe.Version, ReceivingRootId, RelativePath, content);
}

/// <summary>Serves audio from the approved catalog and rechecks the paired endpoints for every outgoing range.</summary>
/// <remarks>2026-11-30: Verify both the agreement and the original offered bytes for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed record DirectPeerAudioSource(LiteDbDesktopPlaylistStore Store, ISharedPlaybackCatalog Playback);

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Offers the authorized file and serves bounded requests on the same pinned connection.</summary>
    /// <remarks>2026-11-30: Tie each served range to the exact published version and the initial content offer for TEST-PEERSYNC-001.</remarks>
    internal async Task ServeAudioAsync(DirectPeerControlFrame first, DirectPeerAudioSource source, CancellationToken token)
    {
        var request = DirectPeerAudioWire.ReadDescribe(first);
        var authorized = await source.Store.ReadDirectPeerAudioSourceAsync(request, local, Peer, token).ConfigureAwait(false);
        if (authorized is not Outcome<DirectPeerCatalogTarget>.Success { Value: var catalog } ||
            await source.Playback.ResolveAsync(catalog, request.TrackId, token).ConfigureAwait(false) is not Outcome<SharedPlaybackMedia>.Success { Value: var media })
            return;

        await using var file = new FileStream(media.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        var length = file.Length;
        if (length <= 0)
            return;
        var (offer, pinnedChunks) = await PinAudioAsync(file, length, token).ConfigureAwait(false);
        if (file.Length != length || !await StillAuthorizedAsync().ConfigureAwait(false))
            return;

        await channel.WriteAsync(new(DirectPeerControlKind.AudioOffer, first.ScopeId, first.CorrelationId, DirectPeerAudioWire.Encode(offer)), token)
            .ConfigureAwait(false);
        while (await channel.ReadAsync(token).ConfigureAwait(false) is { Kind: DirectPeerControlKind.AudioRead } frame && frame.ScopeId == first.ScopeId)
        {
            var range = DirectPeerAudioWire.ReadRangeRequest(frame.Payload);
            if (!ValidRead(offer, range) || !await StillAuthorizedAsync().ConfigureAwait(false))
                return;

            var bytes = new byte[range.Count];
            file.Position = range.Offset;
            await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            var digest = SHA256.HashData(bytes);
            var index = checked((int)(range.Offset / DirectPeerAudioWire.ChunkBytes));
            if (!digest.AsSpan().SequenceEqual(pinnedChunks[index]) || !await StillAuthorizedAsync().ConfigureAwait(false))
                return;
            var payload = new DirectPeerAudioRange(range.Offset, ImmutableCollectionsMarshal.AsImmutableArray(bytes), Convert.ToHexString(digest));
            await channel.WriteAsync(new(DirectPeerControlKind.AudioRange, frame.ScopeId, frame.CorrelationId,
                DirectPeerAudioWire.Encode(payload, offer.Digest)), token)
                .ConfigureAwait(false);
            if (range.Offset + range.Count == offer.Length)
                return;
        }

        async Task<bool> StillAuthorizedAsync() => await source.Store.ReadDirectPeerAudioSourceAsync(request, local, Peer, token).ConfigureAwait(false)
            is Outcome<DirectPeerCatalogTarget>.Success { Value: var current } && catalog == current;
    }

    /// <summary>Describes the reviewed version and consumes the pinned reply for this exact request.</summary>
    internal async Task<DirectPeerAudioContent> DescribeAudioAsync(DirectPeerAudioDescribe request, CancellationToken token)
    {
        var correlation = Guid.NewGuid();
        await channel.WriteAsync(new(DirectPeerControlKind.AudioDescribe, request.AgreementId, correlation, DirectPeerAudioWire.Encode(request)), token)
            .ConfigureAwait(false);
        return DirectPeerAudioWire.ReadOffer(await ReadResponseAsync(DirectPeerControlKind.AudioOffer, request.AgreementId, correlation, token)
            .ConfigureAwait(false));
    }

    /// <summary>Receives or reuses verified audio under the approved root and returns its local publication receipt.</summary>
    /// <remarks>2026-11-30: Bind authenticated ranges, durable staging and publication for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    internal async Task<Outcome<DirectPeerAudioAdmission>> ReceiveAudioToAsync(DirectPeerAudioPull pull, LiteDbDesktopPlaylistStore store,
        string approvedRoot, FileStream staging, CancellationToken token)
    {
        try
        {
            var content = await DescribeAudioAsync(pull.Describe, token).ConfigureAwait(false);
            var offer = pull.Bind(Peer.InstanceId, content);
            var admitted = await store.AdmitDirectPeerAudioAsync(offer, Peer, pull.Describe.ScopeDigest, token).ConfigureAwait(false);
            if (admitted is not Outcome<DirectPeerAudioOffset>.Success)
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectPeerAudioOffset, DirectPeerAudioAdmission>(admitted);
            var localReceipt = await store.PublishDirectPeerAudioAsync(offer, Peer, pull.Describe.ScopeDigest, approvedRoot, staging, token)
                .ConfigureAwait(false);
            if (localReceipt is not Outcome<DirectPeerAudioAdmission>.Invalid { Issues: [{ Code: "direct-peer-audio-stage-incomplete" }] })
                return localReceipt;
            var received = await store.ReceiveDirectPeerAudioAsync(offer, Peer, pull.Describe.ScopeDigest, staging,
                checkpoint => ReadAudioAsync(pull.Describe.AgreementId, content, checkpoint.VerifiedBytes, token), token).ConfigureAwait(false);
            return received is Outcome<DirectPeerAudioOffset>.Success
                ? await store.PublishDirectPeerAudioAsync(offer, Peer, pull.Describe.ScopeDigest, approvedRoot, staging, token).ConfigureAwait(false)
                : LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectPeerAudioOffset, DirectPeerAudioAdmission>(received);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new Outcome<DirectPeerAudioAdmission>.Cancelled(); }
        catch (InvalidDataException) { return new Outcome<DirectPeerAudioAdmission>.Invalid([new("direct-peer-audio-offer-unavailable")]); }
        catch (IOException) { return new Outcome<DirectPeerAudioAdmission>.DependencyFailure("direct-peer-audio-exchange-unavailable", true); }
    }

    /// <summary>Asks for one bounded contiguous block at a time after the receiver flushes the preceding range.</summary>
    internal async IAsyncEnumerable<DirectPeerAudioRange> ReadAudioAsync(Guid agreement, DirectPeerAudioContent offer, long from,
        [EnumeratorCancellation] CancellationToken token)
    {
        while (from < offer.Length)
        {
            var count = (int)Math.Min(DirectPeerAudioWire.ChunkBytes, offer.Length - from);
            var request = new DirectPeerAudioRead(offer.Digest, from, count);
            var correlation = Guid.NewGuid();
            await channel.WriteAsync(new(DirectPeerControlKind.AudioRead, agreement, correlation, DirectPeerAudioWire.Encode(request)), token)
                .ConfigureAwait(false);
            var bytes = await ReadResponseAsync(DirectPeerControlKind.AudioRange, agreement, correlation, token).ConfigureAwait(false);
            yield return DirectPeerAudioWire.ReadRange(bytes, request);
            from += count;
        }
    }

    private static bool ValidRead(DirectPeerAudioContent offer, DirectPeerAudioRead range) =>
        range.Offset >= 0 && range.Offset < offer.Length && range.Offset % DirectPeerAudioWire.ChunkBytes == 0 &&
        range.Count == Math.Min(DirectPeerAudioWire.ChunkBytes, offer.Length - range.Offset) && range.Digest.Equals(offer.Digest, StringComparison.Ordinal);

    private static async Task<(DirectPeerAudioContent Offer, List<byte[]> Chunks)> PinAudioAsync(FileStream file, long length, CancellationToken token)
    {
        var chunks = new List<byte[]>();
        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[DirectPeerAudioWire.ChunkBytes];
        for (var remaining = length; remaining > 0; )
        {
            var count = (int)Math.Min(remaining, buffer.Length);
            await file.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            var bytes = buffer.AsSpan(0, count);
            content.AppendData(bytes);
            chunks.Add(SHA256.HashData(bytes));
            remaining -= count;
        }
        return (new(length, Convert.ToHexString(content.GetHashAndReset())), chunks);
    }
}
