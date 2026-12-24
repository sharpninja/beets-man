using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Returns the receiver roots and exact source acknowledgment using only locally published metadata evidence.</summary>
internal sealed record RegisteredNativeAudioGrant(StartRegisteredNativeReplicaAudio Command, RegisteredNativeReplicaAudioRequest Request,
    Guid ReceivingRootId, string MusicRoot, long StartingCheckpoint);

/// <summary>Owns Registered Host media admission, durable range progress, and verified local file receipts.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-baseline-resume fence every write and retain independent metadata readiness.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RegisteredAudioAdmissions = "registered_native_media_admissions";
    private const string RegisteredAudioTransfers = "registered_native_media_transfers";
    private const string RegisteredAudioFiles = "registered_native_media_files";

    internal Task<Outcome<RegisteredNativeAudioGrant>> ReadRegisteredNativeAudioGrantAsync(StartRegisteredNativeReplicaAudio command,
        CancellationToken token) => OnLaneAsync(() =>
        ReadRegisteredNativeAudioGrant(command) is { } grant ? new Outcome<RegisteredNativeAudioGrant>.Success(grant) :
            RegisteredAudioAuthorityDenied<RegisteredNativeAudioGrant>(), token);

    internal Task<Outcome<NativeApprovedReplicaMedia>> AdmitRegisteredNativeAudioAsync(RegisteredNativeAudioGrant grant,
        NativeApprovedReplicaMedia approval, CancellationToken token) => OnLaneAsync(() => Transact(() =>
    {
        if (ReadRegisteredNativeAudioGrant(grant.Command) != grant || !NativeReplicaMedia.IsApproved(approval) ||
            approval.Manifest.Scope != grant.Request.Scope)
            return RegisteredAudioAuthorityDenied<NativeApprovedReplicaMedia>();

        var admissions = database.GetCollection<BsonDocument>(RegisteredAudioAdmissions);
        var owner = RegisteredAudioAdmissionDocument(grant, approval.ApprovedManifestDigest, approval.Manifest.Files.Length);
        var prior = admissions.FindById(owner["_id"]);
        if (prior is not null && !prior.Equals(owner))
            return new Outcome<NativeApprovedReplicaMedia>.Conflict("native-replica-audio-manifest-changed", null);
        var transfers = database.GetCollection<BsonDocument>(RegisteredAudioTransfers);
        for (var ordinal = 0; ordinal < approval.Manifest.Files.Length; ordinal++)
        {
            token.ThrowIfCancellationRequested();
            var file = approval.Manifest.Files[ordinal];
            if (file.FileId != NativeReplicaMedia.FileId(grant.Request.Scope, file.RelativePath) ||
                !file.StableItemIds.All(id => MediaTrackOwned(grant.Request.Scope, id)))
                return new Outcome<NativeApprovedReplicaMedia>.Conflict("native-replica-audio-file-owner-changed", null);
            var key = new NativeReplicaMediaFileKey(grant.Request.Scope, approval.ApprovedManifestDigest, file.FileId);
            var identity = RegisteredAudioTransferIdentity(owner["_id"].AsDocument, key, file, ordinal);
            var id = RegisteredAudioTransferKey(owner["_id"].AsDocument, file.FileId);
            var retained = transfers.FindById(id);
            if (prior is not null)
            {
                if (ReadRegisteredAudioCheckpoint(retained, key, identity, file) is null)
                    return new Outcome<NativeApprovedReplicaMedia>.Conflict("native-replica-audio-file-receipt-invalid", null);
                continue;
            }
            if (retained is not null)
                return new Outcome<NativeApprovedReplicaMedia>.Conflict("native-replica-audio-file-owner-changed", null);
            var checkpoint = NativeReplicaMedia.Start(key);
            transfers.Insert(new BsonDocument
            {
                ["_id"] = id, ["Identity"] = identity, ["State"] = "Staging", ["VerifiedBytes"] = checkpoint.VerifiedBytes,
                ["VerifiedPrefixDigest"] = checkpoint.PrefixSha256
            });
        }
        if (prior is null) admissions.Insert(owner);
        return new Outcome<NativeApprovedReplicaMedia>.Success(approval);
    }, token), token);

    internal Task<Outcome<NativeReplicaMediaCheckpoint>> ReadRegisteredNativeAudioCheckpointAsync(RegisteredNativeAudioGrant grant,
        NativeReplicaMediaFileKey key, NativeReplicaMediaFile file, int ordinal, CancellationToken token) => OnLaneAsync(() =>
        ReadRegisteredAudioLease(grant, key, file, ordinal) is { } lease ? new Outcome<NativeReplicaMediaCheckpoint>.Success(lease.Checkpoint) :
            RegisteredAudioAuthorityDenied<NativeReplicaMediaCheckpoint>(), token);

    internal Task<Outcome<NativeReplicaMediaCheckpoint>> SaveRegisteredNativeAudioCheckpointAsync(RegisteredNativeAudioGrant grant,
        NativeReplicaMediaFile file, int ordinal, NativeReplicaMediaCheckpoint current, NativeReplicaMediaCheckpoint next,
        CancellationToken token) => OnLaneAsync(() => Transact(() =>
    {
        if (ReadRegisteredAudioLease(grant, current.File, file, ordinal) is not { } lease)
            return RegisteredAudioAuthorityDenied<NativeReplicaMediaCheckpoint>();
        if (lease.Checkpoint != current || next.File != current.File || current.VerifiedBytes >= file.Length ||
            next.VerifiedBytes != current.VerifiedBytes + Math.Min(file.Length - current.VerifiedBytes, NativeReplicaMedia.RangeBytes) ||
            !NativeReplicaMedia.IsDigest(next.PrefixSha256) ||
            next.VerifiedBytes == file.Length && !string.Equals(next.PrefixSha256, file.Sha256, StringComparison.Ordinal))
            return new Outcome<NativeReplicaMediaCheckpoint>.Conflict("native-replica-audio-checkpoint-changed", lease.Checkpoint.VerifiedBytes);
        lease.Transfer["State"] = "Staging";
        lease.Transfer["VerifiedBytes"] = next.VerifiedBytes;
        lease.Transfer["VerifiedPrefixDigest"] = next.PrefixSha256;
        return database.GetCollection<BsonDocument>(RegisteredAudioTransfers).Update(lease.Transfer)
            ? new Outcome<NativeReplicaMediaCheckpoint>.Success(next)
            : new Outcome<NativeReplicaMediaCheckpoint>.Conflict("native-replica-audio-checkpoint-changed", null);
    }, token), token);

    internal Task<Outcome<NativeReplicaMediaReadback>> CommitRegisteredNativeAudioAsync(RegisteredNativeAudioGrant grant,
        NativeReplicaMediaFile file, int ordinal, NativeReplicaMediaCheckpoint expected, Func<string, NativeReplicaMediaReadback> observe,
        CancellationToken token) => OnLaneAsync(() => Transact(() =>
    {
        if (ReadRegisteredAudioLease(grant, expected.File, file, ordinal) is not { } lease)
            return RegisteredAudioAuthorityDenied<NativeReplicaMediaReadback>();
        if (lease.Checkpoint != expected)
            return new Outcome<NativeReplicaMediaReadback>.Conflict("native-replica-audio-checkpoint-changed", lease.Checkpoint.VerifiedBytes);
        var files = database.GetCollection<BsonDocument>(RegisteredAudioFiles);
        var owner = RegisteredAudioOwnerKey(grant);
        var receipts = file.StableItemIds.Select(item => RegisteredAudioFileReceipt(grant, lease, item, owner)).ToArray();
        if (receipts.Any(receipt => files.FindById(receipt["_id"]) is { } old && !old.Equals(receipt)))
            return new Outcome<NativeReplicaMediaReadback>.Conflict("native-replica-audio-file-receipt-changed", null);

        token.ThrowIfCancellationRequested();
        var result = observe(grant.MusicRoot);
        if (result.File != expected.File)
            return new Outcome<NativeReplicaMediaReadback>.Conflict("native-replica-audio-readback-mismatch", null);
        var available = result.Status is NativeReplicaMediaStatus.Reused or NativeReplicaMediaStatus.Complete;
        if (available && (result.VerifiedBytes != file.Length || !string.Equals(result.Sha256, file.Sha256, StringComparison.Ordinal) ||
            result.Status == NativeReplicaMediaStatus.Complete && expected.VerifiedBytes != file.Length))
            return new Outcome<NativeReplicaMediaReadback>.Conflict("native-replica-audio-readback-mismatch", null);
        if (available)
            foreach (var receipt in receipts)
                if (files.FindById(receipt["_id"]) is null) files.Insert(receipt);
        lease.Transfer["State"] = available ? "Available" : "Staging";
        return database.GetCollection<BsonDocument>(RegisteredAudioTransfers).Update(lease.Transfer)
            ? new Outcome<NativeReplicaMediaReadback>.Success(result)
            : new Outcome<NativeReplicaMediaReadback>.Conflict("native-replica-audio-file-receipt-changed", null);
    }, token), token);

    private RegisteredNativeAudioGrant? ReadRegisteredNativeAudioGrant(StartRegisteredNativeReplicaAudio command)
    {
        var reviewed = command.Reviewed;
        var terms = reviewed.Terms;
        if (!RegisteredNativeReplicaBaselineHandlers.IsAuthorized(reviewed, terms.LibraryId, terms.DesktopInstanceId) ||
            IsRegisteredNativeReplicaRevoked(terms.LibraryId, terms.AgreementId, terms.DesktopInstanceId))
            return null;
        var saved = PendingRecords().FindById(OperationId(new(terms.DesktopInstanceId, command.SnapshotId)));
        if (saved is null || !RegisteredRevocationText(saved, "State", "Accepted") || !saved["Payload"].IsDocument)
            return null;
        var payload = saved["Payload"].AsDocument;
        if (!payload["ReceivingRootId"].IsGuid || AudioRoots().FindById(payload["ReceivingRootId"].AsGuid) is not { } receiving)
            return null;
        var root = ReadAudioRoot(receiving);
        var job = new RegisteredNativeReplicaBaselineJob(reviewed, command.SnapshotId, command.LocalCatalogId, root.Id, root.AbsolutePath);
        if (!RegisteredAdmissionMatches(saved, job) || ReadRegisteredBaselineReceipt(saved, job) is not { } receipt ||
            ReadNativeMediaOwner(command.LocalCatalogId, terms.LibraryId) is not { } local || local.ProfileId != receipt.ProfileId ||
            !SameAudioRoot(root.AbsolutePath, local.MusicRoot))
            return null;
        var binding = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(NativeReplicaEnrollmentId(terms.LibraryId, terms.AgreementId));
        if (binding is null || !NativeBaselineGuid(binding["LocalCatalogId"], command.LocalCatalogId) ||
            !NativeBaselineGuid(binding["PeerInstanceId"], terms.OperatorInstanceId) ||
            !RegisteredRevocationText(binding, "Transport", nameof(NativeApplyRoute.RegisteredHost)) ||
            !RegisteredRevocationText(binding, "State", "Active") ||
            !RegisteredRevocationText(binding, "ApprovedScopeDigest", reviewed.ScopeDigest) ||
            !binding["ApprovalRevision"].IsInt64 || binding["ApprovalRevision"].AsInt64 != reviewed.AgreementRevision)
            return null;
        var key = new NativeReplicaOperationKey(terms.LibraryId, terms.AgreementId, terms.OperatorInstanceId, command.SnapshotId);
        return new(command, new(reviewed.AgreementRevision, reviewed.ScopeDigest,
            new(key, command.LocalCatalogId, receipt.ManifestDigest, receipt.ApprovalDigest)), root.Id, root.AbsolutePath, receipt.StartingCheckpoint);
    }

    private RegisteredAudioLease? ReadRegisteredAudioLease(RegisteredNativeAudioGrant grant, NativeReplicaMediaFileKey key,
        NativeReplicaMediaFile file, int ordinal)
    {
        if (ReadRegisteredNativeAudioGrant(grant.Command) != grant || key.Scope != grant.Request.Scope || file.FileId != key.FileId ||
            !file.StableItemIds.All(id => MediaTrackOwned(key.Scope, id)))
            return null;
        var owner = RegisteredAudioOwnerKey(grant);
        var admission = database.GetCollection<BsonDocument>(RegisteredAudioAdmissions).FindById(owner);
        if (admission is null || !admission["FileCount"].IsInt32 || ordinal < 0 || ordinal >= admission["FileCount"].AsInt32 ||
            !admission.Equals(RegisteredAudioAdmissionDocument(grant, key.ApprovedManifestDigest, admission["FileCount"].AsInt32)))
            return null;
        var transfer = database.GetCollection<BsonDocument>(RegisteredAudioTransfers).FindById(RegisteredAudioTransferKey(owner, file.FileId));
        var checkpoint = ReadRegisteredAudioCheckpoint(transfer, key, RegisteredAudioTransferIdentity(owner, key, file, ordinal), file);
        return checkpoint is not null && transfer is not null ? new(transfer, checkpoint, file) : null;
    }

    private static NativeReplicaMediaCheckpoint? ReadRegisteredAudioCheckpoint(BsonDocument? row, NativeReplicaMediaFileKey key,
        BsonDocument identity, NativeReplicaMediaFile file)
    {
        if (row is null || !row["Identity"].IsDocument || !row["Identity"].AsDocument.Equals(identity) ||
            !row["VerifiedBytes"].IsInt64 || !row["VerifiedPrefixDigest"].IsString || !IsNativeDigest(row["VerifiedPrefixDigest"].AsString) ||
            (!RegisteredRevocationText(row, "State", "Available") && !RegisteredRevocationText(row, "State", "Staging")))
            return null;
        var count = row["VerifiedBytes"].AsInt64;
        var digest = row["VerifiedPrefixDigest"].AsString;
        return count >= 0 && count <= file.Length && (count == file.Length || count % NativeReplicaMedia.RangeBytes == 0) &&
            (count != file.Length || string.Equals(digest, file.Sha256, StringComparison.Ordinal)) &&
            (count != 0 || string.Equals(digest, NativeReplicaMedia.Start(key).PrefixSha256, StringComparison.Ordinal))
            ? new(key, count, digest) : null;
    }

    private static BsonDocument RegisteredAudioOwnerKey(RegisteredNativeAudioGrant grant)
    {
        var scope = grant.Request.Scope;
        return new()
        {
            ["LibraryId"] = scope.Baseline.LibraryId, ["AgreementId"] = scope.Baseline.AgreementId, ["SnapshotId"] = scope.Baseline.OperationId,
            ["DesktopInstanceId"] = grant.Command.Reviewed.Terms.DesktopInstanceId, ["LocalCatalogId"] = scope.LocalCatalogId
        };
    }

    private static BsonDocument RegisteredAudioAdmissionDocument(RegisteredNativeAudioGrant grant, string digest, int fileCount) => new()
    {
        ["_id"] = RegisteredAudioOwnerKey(grant), ["Version"] = 1, ["SourceInstanceId"] = grant.Request.Scope.Baseline.OriginInstanceId,
        ["AgreementRevision"] = grant.Request.AgreementRevision, ["ScopeDigest"] = grant.Request.ScopeDigest,
        ["SourceManifestDigest"] = grant.Request.Scope.SourceManifestDigest, ["MetadataApprovalDigest"] = grant.Request.Scope.MetadataApprovalDigest,
        ["ReceivingRootId"] = grant.ReceivingRootId, ["MusicRoot"] = grant.MusicRoot, ["ManifestDigest"] = digest, ["FileCount"] = fileCount
    };

    private static BsonDocument RegisteredAudioTransferKey(BsonDocument owner, Guid fileId) => new() { ["Owner"] = owner, ["FileId"] = fileId };

    private static BsonDocument RegisteredAudioTransferIdentity(BsonDocument owner, NativeReplicaMediaFileKey key, NativeReplicaMediaFile file,
        int ordinal) => new()
    {
        ["Owner"] = owner, ["ManifestDigest"] = key.ApprovedManifestDigest, ["FileId"] = file.FileId, ["Ordinal"] = ordinal,
        ["RelativePath"] = file.RelativePath, ["Length"] = file.Length, ["Sha256"] = file.Sha256,
        ["StableItemIds"] = new BsonArray(file.StableItemIds.Select(item => new BsonValue(item)))
    };

    private static BsonDocument RegisteredAudioFileKey(Guid library, Guid catalog, Guid item) =>
        new() { ["LibraryId"] = library, ["LocalCatalogId"] = catalog, ["StableItemId"] = item };

    private static BsonDocument RegisteredAudioFileReceipt(RegisteredNativeAudioGrant grant, RegisteredAudioLease lease, Guid item,
        BsonDocument owner) => new()
    {
        ["_id"] = RegisteredAudioFileKey(grant.Request.Scope.Baseline.LibraryId, grant.Request.Scope.LocalCatalogId, item),
        ["Owner"] = owner, ["FileId"] = lease.File.FileId, ["ManifestDigest"] = lease.Checkpoint.File.ApprovedManifestDigest,
        ["RelativePath"] = lease.File.RelativePath, ["Length"] = lease.File.Length, ["Sha256"] = lease.File.Sha256,
        ["ReceivingRootId"] = grant.ReceivingRootId
    };

    private static Outcome<T> RegisteredAudioAuthorityDenied<T>() => new Outcome<T>.Conflict("native-replica-audio-authority-changed", null);

    private sealed record RegisteredAudioLease(BsonDocument Transfer, NativeReplicaMediaCheckpoint Checkpoint, NativeReplicaMediaFile File);
}
