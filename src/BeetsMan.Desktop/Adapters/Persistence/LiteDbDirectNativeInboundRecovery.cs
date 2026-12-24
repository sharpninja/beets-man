using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reopens only the next original prepared frame for the current signed and admitted direct peer.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation can restore local work without contacting the sender.</remarks>
    internal Task<Outcome<DirectNativeEditFrame?>> ReadPreparedDirectNativeEditFrameAsync(DirectNativeEditScope scope,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeEditFrame?>(repository =>
        {
            if (!DirectNativeEditDirection(scope, peer, local) ||
                ResolveDirectNativeEditBinding(repository, scope, local, peer) is not { } authority ||
                !TryDirectNativeEditCursor(scope, scope.AuthorInstanceId, authority.IsBaselineSource, out var through))
                return NativeEditDenied<DirectNativeEditFrame?>();
            if (through == long.MaxValue)
                return new Outcome<DirectNativeEditFrame?>.Success(null);

            var rows = PendingRecords().Find(Query.EQ("DirectAgreementId", scope.AgreementId)).Where(row =>
                RegisteredRevocationText(row, "CommandType", DirectNativeEditReceiptType) && RegisteredRevocationText(row, "State", "Prepared") &&
                NativeBaselineGuid(row["LibraryId"], scope.LibraryId) && NativeBaselineGuid(row["OriginInstanceId"], scope.AuthorInstanceId) &&
                NativeBaselineGuid(row["RecipientInstanceId"], scope.RecipientInstanceId) && NativeBaselineGuid(row["SnapshotId"], scope.BaselineSnapshotId) &&
                row["Position"].IsInt64 && row["Position"].AsInt64 == through + 1).Take(2).ToArray();
            if (rows.Length == 0)
                return new Outcome<DirectNativeEditFrame?>.Success(null);
            if (rows.Length > 1)
                return new Outcome<DirectNativeEditFrame?>.Conflict("direct-native-edit-inbound-recovery-position-ambiguous", through);
            var row = rows[0];
            var retained = NativeInboundRecoveryEnvelope.Read(row[NativeInboundRecoveryEnvelope.Column], DirectNativeEditJson.Default.DirectNativeEditFrame,
                authority.Binding, "direct-native-edit");
            if (retained is not Outcome<DirectNativeEditFrame?>.Success { Value: { } frame })
                return retained;
            if (!IsDirectNativeEditFrame(frame) || frame.Scope != scope || frame.Delivery.Position != through + 1 ||
                !RegisteredRevocationText(row, "_id", DirectNativeEditReceiptId(frame)))
                return new Outcome<DirectNativeEditFrame?>.DependencyFailure("direct-native-edit-inbound-recovery-proof-invalid", false);

            var admitted = ReadDirectNativeEditAdmission(repository, frame, local, peer);
            return admitted switch
            {
                Outcome<DirectNativeEditAdmission>.Success { Value.Journal.State: NativeApplyState.Prepared } => retained,
                Outcome<DirectNativeEditAdmission>.Success { Value.Journal.State: NativeApplyState.Conflict } =>
                    new Outcome<DirectNativeEditFrame?>.Success(null),
                Outcome<DirectNativeEditAdmission>.Success =>
                    new Outcome<DirectNativeEditFrame?>.Conflict("direct-native-edit-inbound-recovery-journal-changed", through),
                _ => NativeBaselineFailure<DirectNativeEditAdmission, DirectNativeEditFrame?>(admitted)
            };
        }, token), token);
}
