using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore : IRegisteredNativeReplicaRevocationStore
{
    private const string NativeRegisteredRevocation = "RegisteredNativeReplicaRevocation";

    /// <inheritdoc />
    Task<Outcome<bool>> IRegisteredNativeReplicaRevocationStore.RecordRegisteredNativeReplicaRevocationAsync(
        NativeReplicaEnrollmentSnapshot revoked, CancellationToken token) =>
        OnLaneAsync(() => Transact(() => RetainRegisteredNativeReplicaRevocation(revoked), token), token);

    /// <summary>Checks for a terminal Host revocation before publishing an already downloaded Registered Host baseline.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment fences baseline retries even when revocation precedes a local authority projection.</remarks>
    private bool IsRegisteredNativeReplicaRevoked(Guid library, Guid agreement, Guid desktopInstance) =>
        PendingRecords().FindById(RegisteredNativeReplicaRevocationKey(library, agreement, desktopInstance)) is not null;

    private Outcome<bool> RetainRegisteredNativeReplicaRevocation(NativeReplicaEnrollmentSnapshot revoked)
    {
        if (revoked is not { State: NativeReplicaEnrollmentState.Revoked } ||
            !RegisteredNativeReplicaEnrollmentResponse.Matches(revoked, revoked.Terms) || revoked.Terms.SourceNativeCatalogId != revoked.Terms.LibraryId)
            return new Outcome<bool>.Invalid([new("invalid-registered-native-replica-revocation")]);

        var terms = revoked.Terms;
        var pending = PendingRecords();
        var receiptId = RegisteredNativeReplicaRevocationKey(terms.LibraryId, terms.AgreementId, terms.DesktopInstanceId);
        var prior = pending.FindById(receiptId);
        if (prior is not null && !RegisteredNativeReplicaRevocationMatches(prior, revoked))
            return new Outcome<bool>.Conflict("registered-native-replica-revocation-identity-reused", null);

        var active = database.GetCollection<BsonDocument>(NativeReplicaBindings);
        var id = NativeReplicaEnrollmentId(terms.LibraryId, terms.AgreementId);
        var row = active.FindById(id);
        if (row is not null && RegisteredRevocationText(row, "Transport", nameof(NativeApplyRoute.RegisteredHost)))
        {
            if (!row["LocalCatalogId"].IsGuid || row["LocalCatalogId"].AsGuid == Guid.Empty ||
                !row["PeerInstanceId"].IsGuid || row["PeerInstanceId"].AsGuid != terms.OperatorInstanceId ||
                !RegisteredRevocationText(row, "ApprovedScopeDigest", revoked.ScopeDigest) || !row["ApprovalRevision"].IsInt64)
                return new Outcome<bool>.Conflict("registered-native-replica-scope-changed", null);
            if (!RevokeRegisteredNativeProjection(active, id, row, revoked))
                return new Outcome<bool>.Conflict("registered-native-replica-revision-changed", row["ApprovalRevision"].AsInt64);
        }

        if (prior is null)
        {
            pending.Insert(new BsonDocument
            {
                ["_id"] = receiptId, ["CommandType"] = NativeRegisteredRevocation, ["State"] = "Revoked",
                ["LibraryId"] = terms.LibraryId, ["OriginInstanceId"] = terms.DesktopInstanceId,
                ["OperationId"] = RegisteredNativeReplicaRevocationOperation(terms.LibraryId, terms.AgreementId, terms.DesktopInstanceId),
                ["AgreementId"] = terms.AgreementId, ["Payload"] = new BsonDocument
                {
                    ["Version"] = 1,
                    ["Result"] = JsonSerializer.Serialize(revoked, NativeReplicaEnrollmentJson.Default.NativeReplicaEnrollmentSnapshot)
                }
            });
        }
        return pending.FindById(receiptId) is { } stored && RegisteredNativeReplicaRevocationMatches(stored, revoked)
            ? new Outcome<bool>.Success(true) : new Outcome<bool>.DependencyFailure("native-replica-revocation-readback-failed", true);
    }

    /// <summary>Revokes only the exact Registered Host grant and checks the owning projection in the same transaction.</summary>
    private static bool RevokeRegisteredNativeProjection(ILiteCollection<BsonDocument> store, BsonDocument id,
        BsonDocument row, NativeReplicaEnrollmentSnapshot revoked)
    {
        var prior = row["ApprovalRevision"].AsInt64;
        if (RegisteredRevocationText(row, "State", "Revoked"))
            return prior == revoked.AgreementRevision;
        if (!revoked.DesktopApproved || !revoked.OperatorApproved || prior != revoked.AgreementRevision - 1 ||
            !RegisteredRevocationText(row, "State", "Active"))
            return false;

        row["State"] = "Revoked";
        row["ApprovalRevision"] = revoked.AgreementRevision;
        return store.Update(row) && store.FindById(id) is { } stored &&
            RegisteredRevocationText(stored, "State", "Revoked") && stored["ApprovalRevision"].IsInt64 &&
            stored["ApprovalRevision"].AsInt64 == revoked.AgreementRevision;
    }

    private static bool RegisteredNativeReplicaRevocationMatches(BsonDocument row, NativeReplicaEnrollmentSnapshot revoked)
    {
        var terms = revoked.Terms;
        return RegisteredRevocationText(row, "CommandType", NativeRegisteredRevocation) && RegisteredRevocationText(row, "State", "Revoked") &&
            row["LibraryId"].IsGuid && row["LibraryId"].AsGuid == terms.LibraryId &&
            row["AgreementId"].IsGuid && row["AgreementId"].AsGuid == terms.AgreementId &&
            row["OriginInstanceId"].IsGuid && row["OriginInstanceId"].AsGuid == terms.DesktopInstanceId &&
            row["OperationId"].IsGuid && row["OperationId"].AsGuid ==
                RegisteredNativeReplicaRevocationOperation(terms.LibraryId, terms.AgreementId, terms.DesktopInstanceId) &&
            row["Payload"].IsDocument && row["Payload"].AsDocument["Version"].IsInt32 &&
            row["Payload"].AsDocument["Version"].AsInt32 == 1 && RegisteredRevocationText(row["Payload"].AsDocument, "Result",
                JsonSerializer.Serialize(revoked, NativeReplicaEnrollmentJson.Default.NativeReplicaEnrollmentSnapshot));
    }

    private static bool RegisteredRevocationText(BsonDocument row, string name, string expected) =>
        row[name].IsString && string.Equals(row[name].AsString, expected, StringComparison.Ordinal);

    private static string RegisteredNativeReplicaRevocationKey(Guid library, Guid agreement, Guid desktopInstance) =>
        OperationId(new(desktopInstance, RegisteredNativeReplicaRevocationOperation(library, agreement, desktopInstance)));

    private static Guid RegisteredNativeReplicaRevocationOperation(Guid library, Guid agreement, Guid desktopInstance) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"registered-native-replica-revocation/v1/{library:N}/{agreement:N}/{desktopInstance:N}"))
            .AsSpan(0, 16));
}
