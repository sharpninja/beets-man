using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Adapters.PeerSync;

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Serves one pinned origin window and persists each exact cumulative receive acknowledgment.</summary>
    /// <remarks>2026-11-29: Exchange only scoped committed data for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal async Task ServeOperationsAsync(DirectPeerControlFrame first, DirectPeerRecordJournal records, CancellationToken wire, CancellationToken durable)
    {
        var frame = first;
        var pull = DirectPeerRecordWire.ReadPull(frame);
        while (true)
        {
            var page = await records.ReadOutboxAsync(pull.AgreementId, pull.ScopeDigest, local, Peer, pull.AfterSequence,
                pull.UpperSequence, pull.Limit, wire, pull.SnapshotId).ConfigureAwait(false);
            if (page is not Outcome<DirectPeerRecordPage>.Success { Value: var accepted })
                return;

            // A reconnect may already have committed this position before its acknowledgment reached us.
            if (await records.AcknowledgeAsync(pull.AgreementId, pull.ScopeDigest, local, Peer, pull.AfterSequence, durable, pull.SnapshotId)
                .ConfigureAwait(false) is not Outcome<long>.Success)
                return;

            var scope = frame.ScopeId;
            var correlation = frame.CorrelationId;
            await channel.WriteAsync(new(DirectPeerControlKind.OperationsPage, scope, correlation,
                DirectPeerRecordWire.EncodePage(pull.SnapshotId, accepted)), wire).ConfigureAwait(false);
            for (var index = 0; index < accepted.Operations.Length; index++)
            {
                if (await records.CanDeliverAsync(pull, local, Peer, wire).ConfigureAwait(false) is not Outcome<bool>.Success)
                    return;
                var bytes = DirectPeerRecordWire.EncodeOperation(accepted.Operations[index]);
                for (var offset = 0; offset < bytes.Length; offset += DirectPeerBaselineWire.MaximumChunkBytes)
                    await channel.WriteAsync(new(DirectPeerControlKind.OperationRow, scope, correlation,
                        DirectPeerBaselineWire.WriteChunk(index, bytes, offset)), wire).ConfigureAwait(false);
            }

            var through = accepted.AfterSequence + accepted.Operations.Length;
            var ack = await channel.ReadAsync(wire).ConfigureAwait(false);
            if (ack is not { Kind: DirectPeerControlKind.OperationsAcknowledgment } || ack.ScopeId != scope || ack.CorrelationId != correlation ||
                !DirectPeerRecordWire.MatchesAcknowledgment(ack.Payload, pull.SnapshotId, through))
                return;
            if (await records.AcknowledgeAsync(scope, pull.ScopeDigest, local, Peer, through, durable, pull.SnapshotId).ConfigureAwait(false)
                is not Outcome<long>.Success || through == accepted.UpperSequence)
                return;

            if (await channel.ReadAsync(wire).ConfigureAwait(false) is not { Kind: DirectPeerControlKind.OperationsPull } next || next.ScopeId != scope)
                return;
            var continued = DirectPeerRecordWire.ReadPull(next);
            if (continued != (pull with { AfterSequence = through, UpperSequence = accepted.UpperSequence }))
                return;
            pull = continued;
            frame = next;
        }
    }

    /// <summary>Commits ordered pages from the pinned source and acknowledges only the durable contiguous position.</summary>
    /// <remarks>2026-11-29: Resume exact receive progress for TEST-PEERSYNC-001.</remarks>
    internal async Task PullOperationsAsync(DirectPeerRecordPull pull, DirectPeerRecordJournal records, CancellationToken wire, CancellationToken durable)
    {
        var scope = pull.AgreementId;
        while (true)
        {
            var correlation = Guid.NewGuid();
            await channel.WriteAsync(new(DirectPeerControlKind.OperationsPull, scope, correlation, DirectPeerRecordWire.Encode(pull)), wire).ConfigureAwait(false);
            var header = await ReadResponseAsync(DirectPeerControlKind.OperationsPage, scope, correlation, wire).ConfigureAwait(false);
            var (upper, count) = DirectPeerRecordWire.ReadPage(header, pull);
            for (var index = 0; index < count; index++)
            {
                var bytes = await ReadFragmentedRowAsync(DirectPeerControlKind.OperationRow, scope, correlation, index,
                    DirectPeerRecordWire.MaximumOperationBytes, wire).ConfigureAwait(false);
                var operation = DirectPeerRecordWire.ReadOperation(scope, bytes);
                if (operation.SnapshotId != pull.SnapshotId || operation.Sequence != pull.AfterSequence + index + 1)
                    throw new InvalidDataException("Direct peer operation did not match the outstanding sequence.");
                if (await records.ReceiveAsync(operation, pull.ScopeDigest, local, Peer, durable).ConfigureAwait(false)
                    is not Outcome<DirectPeerRecordReceipt>.Success)
                    return;
            }
            var through = pull.AfterSequence + count;
            await channel.WriteAsync(new(DirectPeerControlKind.OperationsAcknowledgment, scope, correlation,
                DirectPeerRecordWire.EncodeAcknowledgment(pull.SnapshotId, through)), wire).ConfigureAwait(false);
            if (through == upper)
                return;
            pull = pull with { AfterSequence = through, UpperSequence = upper };
        }
    }
}
