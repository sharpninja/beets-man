using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Adapters.PeerSync;

internal sealed record DirectNativeEditPoll(DirectNativeEditScope Scope, long ReceivedThrough, DirectNativeEditAck? LatestAcknowledgment,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DirectNativeSupersession? LatestSupersession = null);

[JsonSerializable(typeof(DirectNativeEditPoll))]
internal sealed partial class DirectNativeEditExchangeJson : JsonSerializerContext
{
    internal const int MaximumControlBytes = 4096;
}

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Serves one authorized native metadata position and records the exact receiving acknowledgment.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation replays a lost acknowledgment before sending the next ordered edit.</remarks>
    internal async Task ServeNativeEditAsync(DirectPeerControlFrame first, DirectNativeMetadataReconciler records, CancellationToken token)
    {
        var poll = JsonSerializer.Deserialize(first.Payload.AsSpan(), DirectNativeEditExchangeJson.Default.DirectNativeEditPoll);
        if (poll?.Scope is not { } scope || !scope.IsValid() || scope.AgreementId != first.ScopeId || poll.ReceivedThrough < 0 ||
            scope.AuthorInstanceId != local.InstanceId || scope.RecipientInstanceId != Peer.InstanceId ||
            (poll.LatestAcknowledgment is { } previous && (previous.Scope != scope || previous.Acknowledgment?.Position != poll.ReceivedThrough)) ||
            (poll.LatestSupersession is { } superseded && (poll.LatestAcknowledgment is not null || superseded.Scope != scope || superseded.Position != poll.ReceivedThrough)))
            throw new InvalidDataException("The native edit request does not match this peer scope.");
        if (await records.ReadOutboundHeadAsync(scope, local, Peer, token).ConfigureAwait(false) is not Outcome<long>.Success { Value: var head } ||
            head < poll.ReceivedThrough)
            return;
        if (poll.LatestAcknowledgment is { } replay &&
            await records.AcknowledgeOutboundAsync(replay, local, Peer, token).ConfigureAwait(false) is not Outcome<bool>.Success { Value: true })
            return;

        if (poll.LatestSupersession is { } proof && await records.VerifyAuthorSupersessionAsync(proof, local, Peer, token).ConfigureAwait(false)
            is not Outcome<bool>.Success { Value: true })
            return;

        if (head == poll.ReceivedThrough)
        {
            await WriteNativeReplicaBodyAsync(first, scope, DirectPeerControlKind.NativeEditHeader, DirectPeerControlKind.NativeEditChunk, [], token)
                .ConfigureAwait(false);
            return;
        }

        var position = poll.ReceivedThrough + 1;
        if (await records.ReadOutboundAsync(new(scope, position), local, Peer, token).ConfigureAwait(false) is not
            Outcome<DirectNativeEditFrame?>.Success { Value: { } operation })
            return;
        var body = JsonSerializer.SerializeToUtf8Bytes(operation, DirectNativeEditJson.Default.DirectNativeEditFrame);
        await WriteNativeReplicaBodyAsync(first, scope, DirectPeerControlKind.NativeEditHeader, DirectPeerControlKind.NativeEditChunk, body, token)
            .ConfigureAwait(false);
        var response = await ReadExpectedNativeEditFrameAsync(DirectPeerControlKind.NativeEditAcknowledgment, first.ScopeId, first.CorrelationId, token)
            .ConfigureAwait(false);
        var acknowledgment = JsonSerializer.Deserialize(response.AsSpan(), DirectNativeEditJson.Default.DirectNativeEditAck);
        if (acknowledgment?.Scope != scope || acknowledgment.Acknowledgment?.Position != position)
            throw new InvalidDataException("The native edit acknowledgment does not match the offered position.");
        if (await records.AcknowledgeOutboundAsync(acknowledgment, local, Peer, token).ConfigureAwait(false) is not
            Outcome<bool>.Success { Value: true })
            throw new InvalidDataException("The native edit acknowledgment was rejected by the author.");
    }

    /// <summary>Applies the next immutable writer record and acknowledges only its durable local outcome.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation leaves the receiving cursor unchanged on gaps, conflicts or invalid frames.</remarks>
    internal async Task PullNativeEditAsync(DirectNativeEditScope scope, long through, DirectNativeEditAck? latest,
        DirectNativeMetadataReconciler records, CancellationToken wire, CancellationToken durable, DirectNativeSupersession? supersession = null)
    {
        if (!scope.IsValid() || scope.AuthorInstanceId != Peer.InstanceId || scope.RecipientInstanceId != local.InstanceId || through < 0)
            return;
        var correlation = Guid.NewGuid();
        var request = JsonSerializer.SerializeToUtf8Bytes(new DirectNativeEditPoll(scope, through, latest, supersession),
            DirectNativeEditExchangeJson.Default.DirectNativeEditPoll);
        await channel.WriteAsync(new(DirectPeerControlKind.NativeEditPoll, scope.AgreementId, correlation, [.. request]), wire).ConfigureAwait(false);
        var body = await ReadNativeReplicaBodyAsync(scope, correlation, DirectPeerControlKind.NativeEditHeader, DirectPeerControlKind.NativeEditChunk,
            wire).ConfigureAwait(false);
        if (body.Length == 0)
            return;
        var operation = JsonSerializer.Deserialize(body, DirectNativeEditJson.Default.DirectNativeEditFrame);
        if (through == long.MaxValue || operation?.Scope != scope || operation.Delivery?.Position != through + 1)
            throw new InvalidDataException("The native edit does not match the requested next position.");
        if (await records.ApplyInboundAsync(operation, local, Peer, durable).ConfigureAwait(false) is not Outcome<DirectNativeEditAck>.Success { Value: var ack })
            return;
        var receipt = JsonSerializer.SerializeToUtf8Bytes(ack, DirectNativeEditJson.Default.DirectNativeEditAck);
        await channel.WriteAsync(new(DirectPeerControlKind.NativeEditAcknowledgment, scope.AgreementId, correlation, [.. receipt]), wire).ConfigureAwait(false);
    }

    private async Task<byte[]> ReadNativeReplicaBodyAsync(DirectNativeEditScope scope, Guid correlation, DirectPeerControlKind headerKind,
        DirectPeerControlKind chunkKind, CancellationToken wire)
    {
        var payload = await ReadExpectedNativeEditFrameAsync(headerKind, scope.AgreementId, correlation, wire).ConfigureAwait(false);
        return await ReadNativeReplicaBodyRangesAsync(scope.AgreementId, scope.BaselineSnapshotId, correlation, payload, chunkKind, wire)
            .ConfigureAwait(false);
    }

    private async Task<byte[]> ReadNativeReplicaBodyRangesAsync(Guid agreement, Guid snapshot, Guid correlation, ImmutableArray<byte> payload,
        DirectPeerControlKind chunkKind, CancellationToken wire)
    {
        var description = DirectNativeBaselineWire.ReadHeader(payload);
        if (description.SnapshotId != snapshot || description.Length is < 0 or > DirectPeerBaselineProtocol.MaximumRowBytes)
            throw new InvalidDataException("The native replica record length or snapshot is invalid.");

        var body = new byte[description.Length];
        var offset = 0;
        while (offset < body.Length)
        {
            var chunk = await ReadExpectedNativeEditFrameAsync(chunkKind, agreement, correlation, wire)
                .ConfigureAwait(false);
            if (!DirectNativeBaselineWire.IsExpectedChunk(chunk, offset, body.Length))
                throw new InvalidDataException("A native replica record range is out of order.");
            var bytes = chunk.AsSpan()[DirectNativeBaselineWire.ChunkPrefix..];
            bytes.CopyTo(body.AsSpan(offset));
            offset += bytes.Length;
        }
        if (Convert.ToHexString(SHA256.HashData(body)) != description.Sha256)
            throw new InvalidDataException("The native replica record digest changed in transit.");
        return body;
    }

    private async Task WriteNativeReplicaBodyAsync(DirectPeerControlFrame request, DirectNativeEditScope scope, DirectPeerControlKind headerKind,
        DirectPeerControlKind chunkKind, byte[] body, CancellationToken token)
    {
        if (body.Length > DirectPeerBaselineProtocol.MaximumRowBytes)
            throw new InvalidDataException("The native replica record exceeds the record limit.");
        var header = DirectNativeBaselineWire.WriteHeader(new(scope.BaselineSnapshotId, body.Length, Convert.ToHexString(SHA256.HashData(body))));
        await channel.WriteAsync(new(headerKind, request.ScopeId, request.CorrelationId, header), token).ConfigureAwait(false);
        for (var offset = 0; offset < body.Length;)
        {
            var length = Math.Min(DirectNativeBaselineWire.ChunkBytes, body.Length - offset);
            var chunk = DirectNativeBaselineWire.WriteChunk(offset, body.AsSpan(offset, length));
            await channel.WriteAsync(new(chunkKind, request.ScopeId, request.CorrelationId, chunk), token).ConfigureAwait(false);
            offset += length;
        }
    }

    private async Task<ImmutableArray<byte>> ReadExpectedNativeEditFrameAsync(DirectPeerControlKind kind, Guid scope, Guid correlation,
        CancellationToken token)
    {
        var frame = await channel.ReadAsync(token).ConfigureAwait(false) ?? throw new EndOfStreamException("The native edit connection closed.");
        return frame.Kind == kind && frame.ScopeId == scope && frame.CorrelationId == correlation ? frame.Payload :
            throw new InvalidDataException("The native edit response does not match the request.");
    }
}
