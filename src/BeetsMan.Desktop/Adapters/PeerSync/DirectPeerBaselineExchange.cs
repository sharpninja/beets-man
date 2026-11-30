using System.Collections.Immutable;
using System.Runtime.InteropServices;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Adapters.PeerSync;

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Serves the pinned baseline to its authenticated recipient and confirms the durable receipt.</summary>
    /// <remarks>2026-11-29: Exchange only committed scoped data under FR-PEERSYNC-001#ac-library-baseline.</remarks>
    internal async Task ServeBaselineAsync(DirectPeerControlFrame request, DirectPeerBaselineJournal baseline, CancellationToken wire,
        CancellationToken durable)
    {
        var pull = DirectPeerBaselineWire.ReadPull(request);
        var captured = await baseline.CaptureSourceAsync(pull, local, Peer, durable).ConfigureAwait(false);
        if (captured is not Outcome<DirectPeerBaselineManifest>.Success { Value: var manifest })
            return;
        var scope = pull.AgreementId;
        var correlation = request.CorrelationId;
        await channel.WriteAsync(new(DirectPeerControlKind.BaselineManifest, scope, correlation, DirectPeerBaselineWire.Encode(manifest)), wire).ConfigureAwait(false);
        for (var offset = pull.Offset; offset < manifest.RowCount; offset++)
        {
            var row = await baseline.ReadSourceRowAsync(pull, manifest, offset, local, Peer, wire).ConfigureAwait(false);
            if (row is not Outcome<ImmutableArray<byte>>.Success { Value: var bytes })
                return;
            for (var cursor = 0; cursor < bytes.Length; cursor += DirectPeerBaselineWire.MaximumChunkBytes)
                await channel.WriteAsync(new(DirectPeerControlKind.BaselineRow, scope, correlation,
                    DirectPeerBaselineWire.WriteChunk(offset, bytes, cursor)), wire).ConfigureAwait(false);
        }
        var observed = await ReadResponseAsync(DirectPeerControlKind.BaselineApplied, scope, correlation, wire).ConfigureAwait(false);
        var confirmed = await baseline.ConfirmSourceAsync(pull, manifest, Convert.ToHexString(observed.AsSpan()), local, Peer, durable).ConfigureAwait(false);
        if (confirmed is Outcome<bool>.Success)
            await channel.WriteAsync(new(DirectPeerControlKind.BaselineApplied, scope, correlation, observed), wire).ConfigureAwait(false);
    }

    /// <summary>Stages verified offsets on a pinned connection, then exchanges an exact durable activation receipt.</summary>
    /// <remarks>2026-11-29: Reopen interrupted catalog transfers under TEST-PEERSYNC-001.</remarks>
    internal async Task PullBaselineAsync(DirectPeerBaselinePull pull, DirectPeerBaselineJournal baseline, CancellationToken wire,
        CancellationToken durable)
    {
        var scope = pull.AgreementId;
        var correlation = Guid.NewGuid();
        await channel.WriteAsync(new(DirectPeerControlKind.BaselinePull, scope, correlation, DirectPeerBaselineWire.Encode(pull)), wire).ConfigureAwait(false);
        var header = await ReadResponseAsync(DirectPeerControlKind.BaselineManifest, scope, correlation, wire).ConfigureAwait(false);
        var manifest = DirectPeerBaselineWire.ReadManifest(scope, header);
        if (!DirectPeerBaselineProtocol.IsValid(manifest) || manifest.SourceId != Peer.InstanceId || manifest.TargetId != local.InstanceId ||
            pull.Offset > manifest.RowCount || pull.SnapshotId is { } pinned && pinned != manifest.SnapshotId)
            throw new InvalidDataException("The announced baseline does not match the saved pull scope.");

        if (manifest.RowCount == 0 && await baseline.StageAsync(new(manifest, 0, []), local, Peer, durable).ConfigureAwait(false) is not
            Outcome<DirectPeerBaselineProgress>.Success)
            return;
        for (var offset = pull.Offset; offset < manifest.RowCount; offset++)
        {
            var row = await ReadFragmentedRowAsync(DirectPeerControlKind.BaselineRow, scope, correlation, offset,
                DirectPeerBaselineProtocol.MaximumRowBytes, wire).ConfigureAwait(false);
            if (await baseline.StageAsync(new(manifest, offset, [row]), local, Peer, durable).ConfigureAwait(false) is not
                Outcome<DirectPeerBaselineProgress>.Success)
                return;
        }
        if (await baseline.ActivateAsync(manifest, local, Peer, durable).ConfigureAwait(false) is not Outcome<DirectPeerBaselineProgress>.Success)
            return;

        ImmutableArray<byte> receipt = [.. Convert.FromHexString(manifest.Digest)];
        await channel.WriteAsync(new(DirectPeerControlKind.BaselineApplied, scope, correlation, receipt), wire).ConfigureAwait(false);
        var response = await ReadResponseAsync(DirectPeerControlKind.BaselineApplied, scope, correlation, wire).ConfigureAwait(false);
        if (!receipt.AsSpan().SequenceEqual(response.AsSpan()))
            throw new InvalidDataException("The source returned a different baseline receipt.");
        await baseline.ConfirmReceiverAsync(manifest, local, Peer, durable).ConfigureAwait(false);
    }

    private async Task<ImmutableArray<byte>> ReadFragmentedRowAsync(DirectPeerControlKind kind, Guid scope, Guid correlation, int row, int maximumBytes,
        CancellationToken token)
    {
        var first = await ReadResponseAsync(kind, scope, correlation, token).ConfigureAwait(false);
        var size = DirectPeerBaselineWire.ValidateChunk(first, row, 0, null, maximumBytes);
        var payload = new byte[size];
        first.AsSpan()[DirectPeerBaselineWire.ChunkHeader..].CopyTo(payload);
        var offset = first.Length - DirectPeerBaselineWire.ChunkHeader;
        while (offset < size)
        {
            var next = await ReadResponseAsync(kind, scope, correlation, token).ConfigureAwait(false);
            DirectPeerBaselineWire.ValidateChunk(next, row, offset, size, maximumBytes);
            next.AsSpan()[DirectPeerBaselineWire.ChunkHeader..].CopyTo(payload.AsSpan(offset));
            offset += next.Length - DirectPeerBaselineWire.ChunkHeader;
        }
        return ImmutableCollectionsMarshal.AsImmutableArray(payload);
    }
}
