using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Retains the exact accepted metadata publication as independent authored and receiving media work.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation neither discards unuploaded audio after metadata acknowledgment nor blocks later generations on it.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RegisteredEditUploadKind = "RegisteredEditMediaUpload";
    private const string RegisteredEditReceiveKind = "RegisteredEditMediaReceive";

    /// <summary>Associates the accepted author acknowledgment with an exact audio upload without rewriting the original native approval.</summary>
    private bool RecordRegisteredEditMediaUpload(RegisteredNativeEditAuthority authority, RegisteredNativeAuthorEdit source,
        RegisteredNativeEditReceipt receipt) =>
        source.ImportMedia is not { } media || RecordRegisteredEditMedia(authority,
            new(receipt, source.Approval.Intent.StableEntityId, media), RegisteredEditUploadKind);

    /// <summary>Associates the exact received publication with the already translated local metadata owner.</summary>
    private bool RecordRegisteredEditMediaReceive(RegisteredNativeEditAuthority authority, RegisteredNativeEditPublication publication) =>
        publication.Author.ImportMedia is not { } media || RecordRegisteredEditMedia(authority,
            new(publication.Receipt, publication.Author.Approval.Intent.StableEntityId, media), RegisteredEditReceiveKind);

    private bool RecordRegisteredEditMedia(RegisteredNativeEditAuthority authority, RegisteredNativeEditMediaReference reference, string kind)
    {
        if (!RegisteredNativeEditMediaProtocol.IsReference(reference) || reference.Metadata.LibraryId != authority.Binding.LibraryId)
            return false;
        var table = PendingRecords();
        var id = RegisteredEditMediaWorkId(authority, reference, kind);
        var original = table.FindById(id);
        if (original is not null)
            return ReadRegisteredEditMediaWork(original, authority, kind) == reference;
        table.Insert(new BsonDocument
        {
            ["_id"] = id, ["CommandType"] = kind, ["State"] = "Pending",
            ["LibraryId"] = authority.Binding.LibraryId, ["LocalCatalogId"] = authority.Binding.LocalCatalogId,
            ["OriginInstanceId"] = authority.Recipient, ["AgreementId"] = authority.Access.Enrollment.AgreementId,
            ["SnapshotId"] = authority.Access.SnapshotId, ["Reference"] = JsonSerializer.Serialize(reference,
                RegisteredNativeEditMediaJson.Default.RegisteredNativeEditMediaReference)
        });
        return ReadRegisteredEditMediaWork(table.FindById(id), authority, kind) == reference;
    }

    /// <summary>Returns current eligible media work without requiring the source metadata position still to be unacknowledged.</summary>
    internal Task<Outcome<RegisteredNativeEditMediaReference[]>> ReadRegisteredEditMediaWorkAsync(RegisteredNativeEditAuthority requested,
        bool author, CancellationToken token) =>
        OnLaneAsync(() => Transact<RegisteredNativeEditMediaReference[]>(() =>
        {
            var checkedScope = CheckRegisteredNativeEditAuthority(requested);
            if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativeEditMediaReference[]>(checkedScope);
            var kind = author ? RegisteredEditUploadKind : RegisteredEditReceiveKind;
            var matches = PendingRecords().Find(Query.And(Query.EQ("LibraryId", authority.Binding.LibraryId),
                Query.EQ("OriginInstanceId", authority.Recipient))).Where(row =>
                    RegisteredRevocationText(row, "CommandType", kind) && RegisteredRevocationText(row, "State", "Pending") &&
                    NativeBaselineGuid(row["AgreementId"], authority.Access.Enrollment.AgreementId) &&
                    NativeBaselineGuid(row["SnapshotId"], authority.Access.SnapshotId));
            var pending = new List<RegisteredNativeEditMediaReference>();
            foreach (var row in matches)
            {
                token.ThrowIfCancellationRequested();
                if (ReadRegisteredEditMediaWork(row, authority, kind) is not { } reference)
                    return new Outcome<RegisteredNativeEditMediaReference[]>.DependencyFailure("registered-edit-media-work-invalid", true);
                pending.Add(reference);
            }
            return new Outcome<RegisteredNativeEditMediaReference[]>.Success([.. pending.OrderByDescending(reference => reference.Metadata.HostPosition)]);
        }, token), token);

    /// <summary>Settles only the exact independent media operation under the current selected baseline.</summary>
    internal Task<Outcome<bool>> CompleteRegisteredEditMediaWorkAsync(RegisteredNativeEditAuthority requested,
        RegisteredNativeEditMediaReference reference, bool author, CancellationToken token) =>
        OnLaneAsync(() => Transact<bool>(() =>
        {
            var checkedScope = CheckRegisteredNativeEditAuthority(requested);
            if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, bool>(checkedScope);
            var kind = author ? RegisteredEditUploadKind : RegisteredEditReceiveKind;
            var table = PendingRecords();
            var row = table.FindById(RegisteredEditMediaWorkId(authority, reference, kind));
            if (row is null || ReadRegisteredEditMediaWork(row, authority, kind) != reference)
                return new Outcome<bool>.Conflict("registered-edit-media-work-changed", authority.Position);
            if (RegisteredRevocationText(row, "State", "Complete"))
                return new Outcome<bool>.Success(true);
            row["State"] = "Complete";
            return table.Update(row) ? new Outcome<bool>.Success(true) : new Outcome<bool>.DependencyFailure("registered-edit-media-work-unavailable", true);
        }, token), token);

    private static RegisteredNativeEditMediaReference? ReadRegisteredEditMediaWork(BsonDocument? row, RegisteredNativeEditAuthority authority,
        string kind)
    {
        if (row is null || !NativeBaselineGuid(row["LibraryId"], authority.Binding.LibraryId) ||
            !NativeBaselineGuid(row["LocalCatalogId"], authority.Binding.LocalCatalogId) || !NativeBaselineGuid(row["OriginInstanceId"], authority.Recipient) ||
            !NativeBaselineGuid(row["AgreementId"], authority.Access.Enrollment.AgreementId) || !NativeBaselineGuid(row["SnapshotId"], authority.Access.SnapshotId) ||
            !RegisteredRevocationText(row, "CommandType", kind) ||
            !(RegisteredRevocationText(row, "State", "Pending") || RegisteredRevocationText(row, "State", "Complete")) || !row["Reference"].IsString)
            return null;
        try
        {
            var reference = JsonSerializer.Deserialize(row["Reference"].AsString, RegisteredNativeEditMediaJson.Default.RegisteredNativeEditMediaReference);
            return reference is not null && RegisteredNativeEditMediaProtocol.IsReference(reference) &&
                reference.Metadata.LibraryId == authority.Binding.LibraryId &&
                string.Equals(row["_id"].AsString, RegisteredEditMediaWorkId(authority, reference, kind), StringComparison.Ordinal) ? reference : null;
        }
        catch (JsonException) { return null; }
    }

    private static string RegisteredEditMediaWorkId(RegisteredNativeEditAuthority authority, RegisteredNativeEditMediaReference reference, string kind) =>
        $"{kind}:{authority.Binding.LocalCatalogId:N}:{authority.Recipient:N}:{authority.Access.Enrollment.AgreementId:N}:{RegisteredNativeEditMediaProtocol.TransferId(reference):N}";
}
