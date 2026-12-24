using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Adapters.PeerSync;

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Offers one complete locally published playlist commit to its authenticated replica.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation never offers a private playlist draft or a partially committed batch.</remarks>
    internal async Task ServeNativePlaylistAsync(DirectPeerControlFrame first, LiteDbDesktopPlaylistStore owner, CancellationToken token)
    {
        var poll = JsonSerializer.Deserialize(first.Payload.AsSpan(), DirectNativePlaylistJson.Default.DirectNativePlaylistPoll);
        if (poll?.Scope is not { } scope || !scope.IsValid() || scope.AgreementId != first.ScopeId || poll.ReceivedThrough < 0 ||
            scope.AuthorInstanceId != local.InstanceId || scope.RecipientInstanceId != Peer.InstanceId)
            throw new InvalidDataException("The playlist request does not match this peer scope.");
        var next = await owner.ReadNextNativePlaylistFrameAsync(poll, local, Peer, token).ConfigureAwait(false);
        if (next is not Outcome<DirectNativePlaylistFrame?>.Success { Value: var frame })
            return;
        var body = frame is null ? [] : JsonSerializer.SerializeToUtf8Bytes(frame, DirectNativePlaylistJson.Default.DirectNativePlaylistFrame);
        await WriteNativeReplicaBodyAsync(first, scope, DirectPeerControlKind.NativePlaylistHeader, DirectPeerControlKind.NativePlaylistChunk,
            body, token).ConfigureAwait(false);
        if (frame is null)
            return;
        var response = await ReadExpectedNativeEditFrameAsync(DirectPeerControlKind.NativePlaylistAcknowledgment, first.ScopeId, first.CorrelationId, token)
            .ConfigureAwait(false);
        var ack = JsonSerializer.Deserialize(response.AsSpan(), DirectNativePlaylistJson.Default.DirectNativePlaylistAck);
        if (ack?.Scope != scope || ack.CatalogRevision != frame.CatalogRevision || ack.PreviousRevision != frame.PreviousRevision ||
            await owner.AcknowledgeNativePlaylistFrameAsync(ack, local, Peer, token).ConfigureAwait(false) is not Outcome<bool>.Success { Value: true })
            throw new InvalidDataException("The playlist acknowledgment was rejected by the author.");
    }

    /// <summary>Receives a complete playlist commit and acknowledges only its independently verified local state.</summary>
    internal async Task PullNativePlaylistAsync(DirectNativePlaylistPoll poll, LiteDbDesktopPlaylistStore owner, CancellationToken wire,
        CancellationToken durable)
    {
        var scope = poll.Scope;
        var correlation = Guid.NewGuid();
        var request = JsonSerializer.SerializeToUtf8Bytes(poll, DirectNativePlaylistJson.Default.DirectNativePlaylistPoll);
        await channel.WriteAsync(new(DirectPeerControlKind.NativePlaylistPoll, scope.AgreementId, correlation, [.. request]), wire).ConfigureAwait(false);
        var body = await ReadNativeReplicaBodyAsync(scope, correlation, DirectPeerControlKind.NativePlaylistHeader, DirectPeerControlKind.NativePlaylistChunk,
            wire).ConfigureAwait(false);
        if (body.Length == 0)
            return;
        var frame = JsonSerializer.Deserialize(body, DirectNativePlaylistJson.Default.DirectNativePlaylistFrame);
        if (frame?.Scope != scope || frame.PreviousRevision != poll.ReceivedThrough)
            throw new InvalidDataException("The playlist commit does not match the requested native replica position.");
        if (await owner.ApplyNativePlaylistFrameAsync(frame, local, Peer, durable).ConfigureAwait(false) is not
            Outcome<DirectNativePlaylistApply>.Success { Value.Acknowledgment: { } ack })
            return;
        var receipt = JsonSerializer.SerializeToUtf8Bytes(ack, DirectNativePlaylistJson.Default.DirectNativePlaylistAck);
        await channel.WriteAsync(new(DirectPeerControlKind.NativePlaylistAcknowledgment, scope.AgreementId, correlation, [.. receipt]), wire)
            .ConfigureAwait(false);
    }
}
