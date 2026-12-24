using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Serves the next committed rating to the exact consented TLS peer and replays its last verified receipt.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation prevents a skipped rating or changed nullable value on retry.</remarks>
    internal async Task ServeNativeRatingAsync(DirectPeerControlFrame request, LiteDbDesktopPlaylistStore owner, CancellationToken token)
    {
        var json = DirectNativeRatingJson.Default;
        var poll = JsonSerializer.Deserialize(request.Payload.AsSpan(), json.DirectNativeRatingPoll);
        if (request.Kind != DirectPeerControlKind.NativeRatingPoll || !IsNativeRatingPoll(poll, local, Peer) ||
            poll!.Scope.AgreementId != request.ScopeId)
            throw new InvalidDataException("The rating request does not match this peer scope.");

        var scope = poll.Scope;
        if (poll.LatestAcknowledgment is { } latest &&
            await owner.AcknowledgeDirectNativeRatingAsync(latest, local, Peer, token).ConfigureAwait(false) is not Outcome<bool>.Success { Value: true })
            throw new InvalidDataException("The previous rating acknowledgment was rejected by the author.");
        if (await owner.ReadNextDirectNativeRatingAsync(scope, poll.ThroughPosition, local, Peer, token, poll.LatestSupersession).ConfigureAwait(false) is not
            Outcome<NativeRatingDelivery?>.Success { Value: var rating })
            return;
        if (rating is not null && !IsNextNativeRating(scope, poll.ThroughPosition, rating))
            throw new InvalidDataException("The authored rating is outside this replica position.");

        var response = new DirectNativeRatingReply(scope, poll.ThroughPosition, rating);
        var payload = JsonSerializer.SerializeToUtf8Bytes(response, json.DirectNativeRatingReply);
        await channel.WriteAsync(new(DirectPeerControlKind.NativeRatingDelivery, request.ScopeId, request.CorrelationId, [.. payload]), token)
            .ConfigureAwait(false);
        if (rating is null)
            return;

        var received = await ReadExpectedNativeEditFrameAsync(DirectPeerControlKind.NativeRatingAcknowledgment, request.ScopeId, request.CorrelationId, token)
            .ConfigureAwait(false);
        var acknowledgment = JsonSerializer.Deserialize(received.AsSpan(), json.DirectNativeRatingAck);
        if (!IsExactNativeRatingAcknowledgment(scope, rating, acknowledgment) ||
            await owner.AcknowledgeDirectNativeRatingAsync(acknowledgment!, local, Peer, token).ConfigureAwait(false) is not
                Outcome<bool>.Success { Value: true })
            throw new InvalidDataException("The rating acknowledgment was rejected by the author.");
    }

    /// <summary>Applies one typed nullable rating before acknowledging the same operation and position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation commits receiver progress before its independent network receipt.</remarks>
    internal async Task PullNativeRatingAsync(DirectNativeRatingPoll poll, LiteDbDesktopPlaylistStore owner, CancellationToken wire,
        CancellationToken durable)
    {
        if (!IsNativeRatingPoll(poll, Peer, local))
            throw new InvalidDataException("The rating poll does not match this authenticated replica.");

        var json = DirectNativeRatingJson.Default;
        var scope = poll.Scope;
        var correlation = Guid.NewGuid();
        var request = JsonSerializer.SerializeToUtf8Bytes(poll, json.DirectNativeRatingPoll);
        await channel.WriteAsync(new(DirectPeerControlKind.NativeRatingPoll, scope.AgreementId, correlation, [.. request]), wire)
            .ConfigureAwait(false);
        var bytes = await ReadExpectedNativeEditFrameAsync(DirectPeerControlKind.NativeRatingDelivery, scope.AgreementId, correlation, wire)
            .ConfigureAwait(false);
        var reply = JsonSerializer.Deserialize(bytes.AsSpan(), json.DirectNativeRatingReply);
        if (reply?.Scope != scope || reply.ThroughPosition != poll.ThroughPosition)
            throw new InvalidDataException("The rating response does not match this replica position.");
        if (reply.Delivery is not { } rating)
            return;
        if (!IsNextNativeRating(scope, poll.ThroughPosition, rating))
            throw new InvalidDataException("The rating delivery is outside the next replica position.");

        var applied = await owner.ApplyDirectNativeRatingAsync(scope, rating, local, Peer, durable).ConfigureAwait(false);
        if (applied is not Outcome<DirectNativeRatingAck>.Success { Value: var acknowledgment })
            return;
        if (!IsExactNativeRatingAcknowledgment(scope, rating, acknowledgment))
            throw new InvalidDataException("The retained rating acknowledgment does not match the original operation.");

        var receipt = JsonSerializer.SerializeToUtf8Bytes(acknowledgment, json.DirectNativeRatingAck);
        await channel.WriteAsync(new(DirectPeerControlKind.NativeRatingAcknowledgment, scope.AgreementId, correlation, [.. receipt]), wire)
            .ConfigureAwait(false);
    }

    private static bool IsNativeRatingPoll(DirectNativeRatingPoll? poll, DirectPeerPublicIdentity author, DirectPeerPublicIdentity recipient) =>
        poll is { Scope: { } scope, ThroughPosition: >= 0 } && scope.IsValid() &&
        scope.AuthorInstanceId == author.InstanceId && scope.RecipientInstanceId == recipient.InstanceId &&
        (poll.ThroughPosition == 0 ? poll.LatestAcknowledgment is null && poll.LatestSupersession is null :
            poll.LatestSupersession is { } proof
                ? poll.LatestAcknowledgment is null && proof.Scope == scope && proof.Position == poll.ThroughPosition &&
                    proof.OriginalOperationId != Guid.Empty && proof.ResolutionOperationId != Guid.Empty &&
                    NativeReplicaMedia.IsDigest(proof.DeliveryDigest) && NativeReplicaMedia.IsDigest(proof.ResultDigest)
                : poll.LatestAcknowledgment is { } ack && ack.Scope == scope && ack.Position == poll.ThroughPosition &&
                    ack.OperationId != Guid.Empty && NativeReplicaMedia.IsDigest(ack.DeliveryDigest));

    private static bool IsNextNativeRating(DirectNativeEditScope scope, long through, NativeRatingDelivery rating) =>
        through < long.MaxValue && NativeRatingDeliveryProtocol.IsValid(rating) && rating.Position == through + 1 &&
        rating.Operation.LibraryId == scope.LibraryId && rating.Operation.AgreementId == scope.AgreementId &&
        rating.Operation.OriginInstanceId == scope.AuthorInstanceId && rating.RecipientInstanceId == scope.RecipientInstanceId &&
        rating.SnapshotId == scope.BaselineSnapshotId && rating.AgreementRevision == scope.AgreementRevision &&
        string.Equals(rating.ScopeDigest, scope.ScopeDigest, StringComparison.Ordinal);

    private static bool IsExactNativeRatingAcknowledgment(DirectNativeEditScope scope, NativeRatingDelivery delivery, DirectNativeRatingAck? ack) =>
        ack is not null && ack.Scope == scope && ack.Position == delivery.Position && ack.OperationId == delivery.Operation.OperationId &&
        string.Equals(ack.DeliveryDigest, NativeRatingDeliveryProtocol.Digest(delivery), StringComparison.Ordinal);
}
