using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore : IRegisteredNativeReplicaSetupReader
{
    /// <summary>Reads the original admission from its owning receipt and validates the current approved scope before showing it.</summary>
    Task<Outcome<RegisteredNativeReplicaSetup?>> IRegisteredNativeReplicaSetupReader.ReadSetupAsync(NativeReplicaEnrollmentSnapshot reviewed,
        CancellationToken token) => OnLaneAsync(() => ReadRegisteredNativeReplicaSetup(reviewed, token), token);

    private Outcome<RegisteredNativeReplicaSetup?> ReadRegisteredNativeReplicaSetup(NativeReplicaEnrollmentSnapshot reviewed, CancellationToken token)
    {
        var terms = reviewed.Terms;
        if (!RegisteredNativeReplicaBaselineHandlers.IsAuthorized(reviewed, terms.LibraryId, terms.DesktopInstanceId) ||
            IsRegisteredNativeReplicaRevoked(terms.LibraryId, terms.AgreementId, terms.DesktopInstanceId))
            return SetupChanged("native-replica-baseline-authority-unavailable");
        var rows = PendingRecords().Find(Query.And(Query.EQ("LibraryId", terms.LibraryId), Query.EQ("AgreementId", terms.AgreementId),
                Query.EQ("OriginInstanceId", terms.DesktopInstanceId)))
            .Where(row => RegisteredRevocationText(row, "CommandType", RegisteredNativeBaselineCommand)).Take(2).ToArray();
        if (rows.Length == 0)
            return new Outcome<RegisteredNativeReplicaSetup?>.Success(null);
        token.ThrowIfCancellationRequested();
        if (rows.Length != 1 || rows[0] is not { } row || !row["_id"].IsString || !row["Payload"].IsDocument || !row["OperationId"].IsGuid)
            return SetupChanged("native-replica-baseline-receipt-invalid");
        var payload = row["Payload"].AsDocument;
        if (!payload["LocalCatalogId"].IsGuid || !payload["ReceivingRootId"].IsGuid || !payload["MusicRoot"].IsString)
            return SetupChanged("native-replica-baseline-receipt-invalid");
        var job = new RegisteredNativeReplicaBaselineJob(reviewed, row["OperationId"].AsGuid, payload["LocalCatalogId"].AsGuid,
            payload["ReceivingRootId"].AsGuid, payload["MusicRoot"].AsString);
        if (job.SnapshotId == Guid.Empty || job.LocalCatalogId == Guid.Empty || job.ReceivingRootId == Guid.Empty ||
            !Path.IsPathFullyQualified(job.MusicRoot) || row["_id"].AsString != RegisteredBaselineOperationId(job) ||
            !RegisteredAdmissionMatches(row, job) ||
            AudioRoots().FindById(job.ReceivingRootId) is not { } approved ||
            !string.Equals(ReadAudioRoot(approved).AbsolutePath, job.MusicRoot, NativePathComparison))
            return SetupChanged("native-replica-baseline-admission-changed");

        var accepted = RegisteredRevocationText(row, "State", "Accepted");
        var baseline = accepted ? ReadRegisteredBaselineReceipt(row, job) : null;
        if (accepted ? baseline is null : !RegisteredRevocationText(row, "State", "Admitted"))
            return SetupChanged("native-replica-baseline-receipt-invalid");
        var setup = new RegisteredNativeReplicaSetup(terms.LibraryId, terms.AgreementId, job.SnapshotId, job.LocalCatalogId,
            job.ReceivingRootId, job.MusicRoot, baseline);
        return new Outcome<RegisteredNativeReplicaSetup?>.Success(baseline is null ? setup : setup with
        {
            Audio = ReadRegisteredSetupAudio(new(reviewed, job.SnapshotId, job.LocalCatalogId), token)
        });
    }

    private static Outcome<RegisteredNativeReplicaSetup?> SetupChanged(string code) =>
        new Outcome<RegisteredNativeReplicaSetup?>.Conflict(code, null);
}
