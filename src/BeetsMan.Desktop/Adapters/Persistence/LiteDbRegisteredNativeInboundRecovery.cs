using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reopens only the next original prepared publication for the current admitted Registered replica.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation restores the same owner and cursor without another Host publication.</remarks>
    internal Task<Outcome<RegisteredNativeEditPage?>> ReadPreparedRegisteredNativeInboundPageAsync(
        RegisteredNativeEditAuthority requested, CancellationToken token) => OnLaneAsync(() =>
    {
        var scoped = CheckRegisteredNativeEditAuthority(requested);
        if (scoped is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativeEditPage?>(scoped);
        if (owner.Position == long.MaxValue)
            return new Outcome<RegisteredNativeEditPage?>.Success(null);

        var enrollment = owner.Access.Enrollment;
        var rows = PendingRecords().Find(Query.EQ("LibraryId", enrollment.LibraryId)).Where(row =>
            RegisteredRevocationText(row, "CommandType", RegisteredNativeEditCommand) && RegisteredRevocationText(row, "State", "Admitted") &&
            NativeBaselineGuid(row["AgreementId"], enrollment.AgreementId) && row["Payload"].IsDocument &&
            MatchesRegisteredRecoveryPosition(row["Payload"].AsDocument, owner)).Take(2).ToArray();
        if (rows.Length == 0)
            return new Outcome<RegisteredNativeEditPage?>.Success(null);
        if (rows.Length > 1)
            return new Outcome<RegisteredNativeEditPage?>.Conflict("registered-native-edit-inbound-recovery-position-ambiguous", owner.Position);

        var row = rows[0];
        var retained = NativeInboundRecoveryEnvelope.Read(row["Payload"].AsDocument[NativeInboundRecoveryEnvelope.Column],
            RegisteredNativeEditJson.Default.RegisteredNativeEditPage, owner.Binding, "registered-native-edit");
        if (retained is not Outcome<RegisteredNativeEditPage?>.Success { Value: { } page })
            return retained;
        if (!RegisteredNativeEditWire.IsPage(owner.Access, owner.Recipient, owner.Position, page) || page.Native is null ||
            page.ThroughPosition != owner.Position + 1 ||
            !RegisteredRevocationText(row, "_id", RegisteredInboundOperationId(RegisteredInboundOperation(owner, page))))
            return new Outcome<RegisteredNativeEditPage?>.DependencyFailure("registered-native-edit-inbound-recovery-proof-invalid", false);

        var admitted = ReadRegisteredNativeInbound(owner, page);
        return admitted switch
        {
            Outcome<RegisteredNativeEditAdmission>.Success { Value.Journal.State: NativeApplyState.Prepared } => retained,
            Outcome<RegisteredNativeEditAdmission>.Success { Value.Journal.State: NativeApplyState.Conflict } =>
                new Outcome<RegisteredNativeEditPage?>.Success(null),
            Outcome<RegisteredNativeEditAdmission>.Success =>
                new Outcome<RegisteredNativeEditPage?>.Conflict("registered-native-edit-inbound-recovery-journal-changed", owner.Position),
            _ => NativeBaselineFailure<RegisteredNativeEditAdmission, RegisteredNativeEditPage?>(admitted)
        };
    }, token);

    private static bool MatchesRegisteredRecoveryPosition(BsonDocument payload, RegisteredNativeEditAuthority owner) =>
        NativeBaselineGuid(payload["SnapshotId"], owner.Access.SnapshotId) && NativeBaselineGuid(payload["RecipientInstanceId"], owner.Recipient) &&
        payload["HostPosition"].IsInt64 && payload["HostPosition"].AsInt64 == owner.Position + 1;
}
