using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Restores current Direct import audio after its exact native metadata receipt has become durable.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track and ac-durable-reconciliation allow metadata to progress separately from file reception.</remarks>
    internal Task<Outcome<IReadOnlyList<DirectNativeImportMediaJob>>> ReadPendingDirectImportMediaAsync(DirectPeerPublicIdentity local,
        CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<IReadOnlyList<DirectNativeImportMediaJob>>(repository =>
    {
        var jobs = new List<DirectNativeImportMediaJob>();
        foreach (var generation in PendingRecords().Find(Query.EQ("CommandType", NativeImportAudioGenerationCommand)))
        {
            token.ThrowIfCancellationRequested();
            if (!generation["State"].IsString || !generation["Route"].IsString || !generation["AgreementId"].IsGuid)
                continue;
            var state = generation["State"].AsString;
            var cleanup = string.Equals(state, "Available", StringComparison.Ordinal) && generation["Predecessor"].IsDocument &&
                !(generation["CleanupComplete"].IsBoolean && generation["CleanupComplete"].AsBoolean);
            if (!cleanup && state is not ("Pending" or "Conflict") ||
                !string.Equals(generation["Route"].AsString, DirectImportAudio, StringComparison.Ordinal) ||
                NativeApprovedPeer(repository.Find(generation["AgreementId"].AsGuid), local) is not { } source ||
                ReadDirectImportMediaLease(repository, generation, local, source) is not { } lease)
                continue;
            jobs.Add(new(lease.Offer, source, cleanup));
        }
        return new Outcome<IReadOnlyList<DirectNativeImportMediaJob>>.Success(jobs);
    }, token), token);

    /// <summary>Rechecks the native receiver authorization and exact durable file prefix on each receive operation.</summary>
    internal Task<Outcome<DirectNativeMediaFileAdmission>> ReadDirectImportMediaFileAsync(DirectNativeMediaFileRequest request,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<DirectNativeMediaFileAdmission>(repository =>
        {
            var lease = ReadDirectImportMediaLease(repository, request, local, source);
            return lease is not null && ReadImportMediaCheckpoint(lease.Generation, request.Key) is { } checkpoint
                ? new Outcome<DirectNativeMediaFileAdmission>.Success(new(lease.ApprovedRoot, checkpoint, new(ReadNativeImportPredecessor(lease.Generation))))
                : NativeMediaAuthorityDenied<DirectNativeMediaFileAdmission>();
        }, token), token);

    /// <summary>Retries guarded predecessor cleanup after the exact new playback receipt is durable.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume leaves completed audio in place after an interruption or changed binding.</remarks>
    internal Task<Outcome<bool>> CompleteDirectImportMediaCleanupAsync(DirectNativeMediaFileRequest request,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<bool>(repository =>
        {
            var lease = ReadDirectImportMediaLease(repository, request, local, source);
            if (lease is null || !string.Equals(lease.Generation["State"].AsString, "Available", StringComparison.Ordinal))
                return NativeMediaAuthorityDenied<bool>();
            if (ReadNativeImportPredecessor(lease.Generation) is not { } predecessor ||
                lease.Generation["CleanupComplete"].IsBoolean && lease.Generation["CleanupComplete"].AsBoolean)
                return new Outcome<bool>.Success(true);
            var file = lease.Offer.Approval.Manifest.Files[0];
            if (NativeReplicaMediaOwner.Preview(lease.ApprovedRoot, lease.Offer.Approval, request.FileId).Status != NativeReplicaMediaStatus.Reused)
                return new Outcome<bool>.Conflict("native-import-audio-replacement-unverified", null);
            Outcome<bool> completion;
            try
            {
                completion = NativeReplicaMediaOwner.CompleteImportedAsync(lease.ApprovedRoot, request.Key, file, predecessor, token)
                    .GetAwaiter().GetResult();
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return new Outcome<bool>.DependencyFailure("native-import-audio-cleanup-unavailable", true);
            }
            if (completion is not Outcome<bool>.Success { Value: true })
                return completion;
            lease.Generation["CleanupComplete"] = true;
            return PendingRecords().Update(lease.Generation) ? new Outcome<bool>.Success(true) :
                new Outcome<bool>.DependencyFailure("native-import-audio-cleanup-receipt-write-failed", true);
        }, token), token);

    /// <summary>Advances only the next bounded, flushed prefix on the still-current imported generation.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume rejects cross-generation replay or a missing durable checkpoint.</remarks>
    internal Task<Outcome<NativeReplicaMediaCheckpoint>> SaveDirectImportMediaCheckpointAsync(DirectNativeMediaFileRequest request,
        NativeReplicaMediaCheckpoint expected, NativeReplicaMediaCheckpoint next, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source,
        CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<NativeReplicaMediaCheckpoint>(repository =>
    {
        var lease = ReadDirectImportMediaLease(repository, request, local, source);
        if (lease is null || ReadImportMediaCheckpoint(lease.Generation, request.Key) is not { } checkpoint)
            return NativeMediaAuthorityDenied<NativeReplicaMediaCheckpoint>();
        var file = lease.Offer.Approval.Manifest.Files[0];
        if (expected.File != request.Key || next.File != request.Key || expected.VerifiedBytes < 0 || expected.VerifiedBytes >= file.Length ||
            expected.VerifiedBytes % NativeReplicaMedia.RangeBytes != 0 || !NativeReplicaMedia.IsDigest(next.PrefixSha256) ||
            next.VerifiedBytes != expected.VerifiedBytes + Math.Min(NativeReplicaMedia.RangeBytes, file.Length - expected.VerifiedBytes) ||
            next.VerifiedBytes == file.Length && !string.Equals(next.PrefixSha256, file.Sha256, StringComparison.Ordinal))
            return new Outcome<NativeReplicaMediaCheckpoint>.Invalid([new("native-import-audio-checkpoint-invalid")]);
        if (checkpoint == next)
            return new Outcome<NativeReplicaMediaCheckpoint>.Success(checkpoint);
        if (checkpoint != expected || string.Equals(lease.Generation["State"].AsString, "Available", StringComparison.Ordinal))
            return new Outcome<NativeReplicaMediaCheckpoint>.Conflict("native-import-audio-checkpoint-changed", checkpoint.VerifiedBytes);
        lease.Generation["VerifiedBytes"] = next.VerifiedBytes;
        lease.Generation["VerifiedPrefixDigest"] = next.PrefixSha256;
        return PendingRecords().Update(lease.Generation) ? new Outcome<NativeReplicaMediaCheckpoint>.Success(next) :
            new Outcome<NativeReplicaMediaCheckpoint>.Conflict("native-import-audio-checkpoint-changed", checkpoint.VerifiedBytes);
    }, token), token);

    /// <summary>Serializes file publication and its playback receipt with current Direct consent and generation ownership.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track accepts only independently verified current bytes, including after restart.</remarks>
    internal Task<Outcome<NativeReplicaMediaReadback>> CommitDirectImportMediaAsync(DirectNativeMediaFileRequest request,
        NativeReplicaMediaCheckpoint expected, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source,
        Func<string, NativeReplicaMediaReadback> observe, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<NativeReplicaMediaReadback>(repository =>
        {
            var lease = ReadDirectImportMediaLease(repository, request, local, source);
            if (lease is null || ReadImportMediaCheckpoint(lease.Generation, request.Key) is not { } checkpoint)
                return NativeMediaAuthorityDenied<NativeReplicaMediaReadback>();
            if (checkpoint != expected)
                return new Outcome<NativeReplicaMediaReadback>.Conflict("native-import-audio-checkpoint-changed", checkpoint.VerifiedBytes);
            token.ThrowIfCancellationRequested();
            var readback = observe(lease.ApprovedRoot);
            return RecordImportMediaReadback(lease.Generation, lease.Offer.Approval.Manifest.Files[0], checkpoint, readback);
        }, token), token);

    /// <summary>Verifies the latest scoped import and its independently applied original Direct frame.</summary>
    private DirectImportMediaLease? ReadDirectImportMediaLease(DirectPeerAgreements repository, BsonDocument generation,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source)
    {
        if (!generation["LibraryId"].IsGuid || !generation["LocalCatalogId"].IsGuid || !generation["AgreementId"].IsGuid ||
            !generation["StableEntityId"].IsGuid || !generation["OperationId"].IsGuid || !generation["Position"].IsInt64 ||
            !NativeBaselineGuid(generation["OriginInstanceId"], source.InstanceId) ||
            ReadNativeMediaOwner(generation["LocalCatalogId"].AsGuid, generation["LibraryId"].AsGuid) is not { } binding ||
            !generation["MusicRoot"].IsString || !SameAudioRoot(generation["MusicRoot"].AsString, binding.MusicRoot) ||
            ReadNativeImportedMedia(generation["Media"]) is not { } media)
            return null;
        var operation = generation["OperationId"].AsGuid;
        var agreement = generation["AgreementId"].AsGuid;
        var receipt = PendingRecords().FindById(PlaylistOperationKey(new(source.InstanceId, operation), agreement));
        if (receipt is null || !receipt["State"].IsString || !string.Equals(receipt["State"].AsString, "Accepted", StringComparison.Ordinal) ||
            NativeInboundRecoveryEnvelope.Read(receipt[NativeInboundRecoveryEnvelope.Column], DirectNativeEditJson.Default.DirectNativeEditFrame,
                binding, "direct-native-import-audio") is not Outcome<DirectNativeEditFrame?>.Success { Value: { } frame } ||
            frame.Delivery.ImportMedia != media || frame.Delivery.Position != generation["Position"].AsInt64 ||
            frame.Delivery.Approval.Intent.StableEntityId != generation["StableEntityId"].AsGuid ||
            !receipt["SourceFrameDigest"].IsString ||
            !string.Equals(receipt["SourceFrameDigest"].AsString, DirectNativeEditJson.Fingerprint(frame), StringComparison.Ordinal) ||
            ReadDirectNativeEditAdmission(repository, frame, local, source) is not Outcome<DirectNativeEditAdmission>.Success { Value.Receipt: not null } ||
            DirectNativeImportMedia.Create(frame, binding.LocalCatalogId) is not { } offer)
            return null;
        return new(binding.MusicRoot, generation, offer);
    }

    /// <summary>Finds a request only by the exact current authorized source operation and media identity.</summary>
    private DirectImportMediaLease? ReadDirectImportMediaLease(DirectPeerAgreements repository, DirectNativeMediaFileRequest request,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source)
    {
        var scope = request.Baseline.Scope;
        var key = scope.Baseline;
        var current = PendingRecords().Find(Query.And(Query.EQ("CommandType", NativeImportAudioGenerationCommand),
            Query.EQ("LocalCatalogId", scope.LocalCatalogId), Query.EQ("OperationId", key.OperationId))).Take(2).ToArray();
        return current is [var generation] && generation["Route"].IsString &&
            string.Equals(generation["Route"].AsString, DirectImportAudio, StringComparison.Ordinal) &&
            ReadDirectImportMediaLease(repository, generation, local, source) is { } lease && lease.Offer.FileRequest == request
            ? lease : null;
    }

    /// <summary>Reads the current exact generation's previously flushed prefix from its existing pending record.</summary>
    private static NativeReplicaMediaCheckpoint? ReadImportMediaCheckpoint(BsonDocument generation, NativeReplicaMediaFileKey file) =>
        generation["VerifiedBytes"].IsNull && generation["VerifiedPrefixDigest"].IsNull ? NativeReplicaMedia.Start(file) :
        generation["VerifiedBytes"].IsInt64 && generation["VerifiedBytes"].AsInt64 > 0 && generation["VerifiedPrefixDigest"].IsString &&
            NativeReplicaMedia.IsDigest(generation["VerifiedPrefixDigest"].AsString)
            ? new(file, generation["VerifiedBytes"].AsInt64, generation["VerifiedPrefixDigest"].AsString) : null;

    /// <summary>Commits only the exact current generation readback, or retains the competing file disposition.</summary>
    private Outcome<NativeReplicaMediaReadback> RecordImportMediaReadback(BsonDocument generation, NativeReplicaMediaFile file,
        NativeReplicaMediaCheckpoint checkpoint, NativeReplicaMediaReadback observed)
    {
        if (observed.File != checkpoint.File)
            return new Outcome<NativeReplicaMediaReadback>.Conflict("native-import-audio-readback-mismatch", null);
        if (observed.Status is NativeReplicaMediaStatus.Complete or NativeReplicaMediaStatus.Reused)
        {
            if (observed.VerifiedBytes != file.Length || !string.Equals(observed.Sha256, file.Sha256, StringComparison.Ordinal) ||
                observed.Status == NativeReplicaMediaStatus.Complete && checkpoint.VerifiedBytes != file.Length)
                return new Outcome<NativeReplicaMediaReadback>.Conflict("native-import-audio-readback-mismatch", null);
            generation["State"] = "Available";
        }
        else if (observed.Status == NativeReplicaMediaStatus.Conflict)
            generation["State"] = "Conflict";
        else
            return new Outcome<NativeReplicaMediaReadback>.Success(observed);
        return PendingRecords().Update(generation) ? new Outcome<NativeReplicaMediaReadback>.Success(observed) :
            new Outcome<NativeReplicaMediaReadback>.DependencyFailure("native-import-audio-receipt-write-failed", true);
    }

    private sealed record DirectImportMediaLease(string ApprovedRoot, BsonDocument Generation, DirectNativeImportMediaOffer Offer);
}
