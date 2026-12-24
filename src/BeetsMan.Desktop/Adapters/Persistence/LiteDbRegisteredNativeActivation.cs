using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Names the exact locally published Registered Host catalog and its original accepted metadata snapshot.</summary>
internal sealed record SelectedRegisteredNativeReplica(NativeLibraryBinding Binding, Guid AgreementId, Guid SnapshotId);

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Loads the user's accepted registered local catalog without contacting the source Host.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and ac-mutual-enrollment preserve local readiness through offline startup and revocation.</remarks>
    internal Task<Outcome<SelectedRegisteredNativeReplica?>> ReadSelectedRegisteredNativeReplicaAsync(Guid library, Guid desktop,
        CancellationToken token) => OnLaneAsync(() => ReadSelectedRegisteredNativeReplica(library, desktop), token);

    /// <summary>Projects the same verified registered selection to setup and effective configuration queries.</summary>
    internal Task<Outcome<NativeLibraryBinding?>> ReadSelectedRegisteredNativeBindingAsync(Guid library, Guid desktop, CancellationToken token) =>
        OnLaneAsync(() => ReadSelectedRegisteredNativeReplica(library, desktop) switch
        {
            Outcome<SelectedRegisteredNativeReplica?>.Success success => new Outcome<NativeLibraryBinding?>.Success(success.Value?.Binding),
            var failure => NativeBaselineFailure<SelectedRegisteredNativeReplica?, NativeLibraryBinding?>(failure)
        }, token);

    private Outcome<SelectedRegisteredNativeReplica?> ReadSelectedRegisteredNativeReplica(Guid library, Guid desktop)
    {
        var accepted = PendingRecords().Find(Query.EQ("LibraryId", library)).Where(row =>
            NativeBaselineGuid(row["OriginInstanceId"], desktop) && RegisteredRevocationText(row, "CommandType", RegisteredNativeBaselineCommand) &&
            RegisteredRevocationText(row, "State", "Accepted")).Take(2).ToArray();
        if (accepted.Length == 0) return new Outcome<SelectedRegisteredNativeReplica?>.Success(null);
        if (accepted.Length != 1 || !accepted[0]["AgreementId"].IsGuid || !accepted[0]["OperationId"].IsGuid ||
            !accepted[0]["Payload"].IsDocument || !accepted[0]["BaselineReceipt"].IsDocument ||
            !accepted[0]["IntentDigest"].IsString || !IsNativeDigest(accepted[0]["IntentDigest"].AsString))
            return UnverifiedRegisteredActivation();
        var selection = accepted[0];
        var agreement = selection["AgreementId"].AsGuid;
        var snapshot = selection["OperationId"].AsGuid;
        if (library == Guid.Empty || desktop == Guid.Empty || agreement == Guid.Empty || snapshot == Guid.Empty ||
            !RegisteredRevocationText(selection, "_id", OperationId(new(desktop, snapshot))))
            return UnverifiedRegisteredActivation();

        var payload = selection["Payload"].AsDocument;
        var receipt = selection["BaselineReceipt"].AsDocument;
        if (!payload["Version"].IsInt32 || payload["Version"].AsInt32 != 1 || !payload["SourceInstanceId"].IsGuid ||
            payload["SourceInstanceId"].AsGuid == Guid.Empty || payload["SourceInstanceId"].AsGuid == desktop ||
            !payload["LocalCatalogId"].IsGuid || payload["LocalCatalogId"].AsGuid == Guid.Empty || !payload["ReceivingRootId"].IsGuid ||
            !payload["AgreementRevision"].IsInt64 || payload["AgreementRevision"].AsInt64 <= 0 || !payload["MusicRoot"].IsString ||
            !receipt["Version"].IsInt32 || receipt["Version"].AsInt32 != 1 || !receipt["StartingCheckpoint"].IsInt64 ||
            receipt["StartingCheckpoint"].AsInt64 < 0 || !RegisteredActivationDigest(receipt, "ManifestDigest") ||
            !RegisteredActivationDigest(receipt, "ApprovalDigest") || !RegisteredActivationDigest(receipt, "CatalogSha256"))
            return UnverifiedRegisteredActivation();

        var local = payload["LocalCatalogId"].AsGuid;
        var binding = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(NativeReplicaEnrollmentId(library, agreement));
        if (!RegisteredActivationMatchesAgreement(binding, selection, payload) ||
            ReadNativeMediaOwner(local, library) is not { } owner || owner.ProfileId != local ||
            !SameAudioRoot(payload["MusicRoot"].AsString, owner.MusicRoot) ||
            AudioRoots().FindById(payload["ReceivingRootId"].AsGuid) is not { } approved ||
            !SameAudioRoot(ReadAudioRoot(approved).AbsolutePath, owner.MusicRoot))
            return UnverifiedRegisteredActivation();

        var checkpoint = CatalogCheckpoint(library);
        if (checkpoint is null || !NativeBaselineGuid(checkpoint["OriginInstanceId"], desktop) ||
            !NativeBaselineGuid(checkpoint["LastSnapshotId"], snapshot) || !checkpoint["AppliedRevision"].IsInt64 ||
            checkpoint["AppliedRevision"].AsInt64 < receipt["StartingCheckpoint"].AsInt64)
            return UnverifiedRegisteredActivation();
        return new Outcome<SelectedRegisteredNativeReplica?>.Success(new(owner, agreement, snapshot));
    }

    private static bool RegisteredActivationMatchesAgreement(BsonDocument? binding, BsonDocument selection, BsonDocument payload) =>
        binding is not null && NativeBaselineGuid(binding["LocalCatalogId"], payload["LocalCatalogId"].AsGuid) &&
        NativeBaselineGuid(binding["PeerInstanceId"], payload["SourceInstanceId"].AsGuid) &&
        RegisteredRevocationText(binding, "Transport", nameof(NativeApplyRoute.RegisteredHost)) &&
        RegisteredRevocationText(binding, "ApprovedScopeDigest", selection["IntentDigest"].AsString) &&
        binding["ApprovalRevision"].IsInt64 &&
        (RegisteredRevocationText(binding, "State", "Active") && binding["ApprovalRevision"].AsInt64 == payload["AgreementRevision"].AsInt64 ||
            RegisteredRevocationText(binding, "State", "Revoked") && binding["ApprovalRevision"].AsInt64 - 1 == payload["AgreementRevision"].AsInt64);

    private static bool RegisteredActivationDigest(BsonDocument row, string field) => row[field].IsString && IsNativeDigest(row[field].AsString);

    private static Outcome<SelectedRegisteredNativeReplica?> UnverifiedRegisteredActivation() =>
        new Outcome<SelectedRegisteredNativeReplica?>.Conflict("native-registered-activation-receipt-mismatch", null);
}
