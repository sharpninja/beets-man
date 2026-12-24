using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Applies and retains independently verified local audio effects for the exact sealed review.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit withholds delivery until the approved local work is settled.</remarks>
internal sealed class NativeRemovalBatchFiles(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker, INativeLocalAudioFileOwner audio)
    : INativeRemovalBatchFiles
{
    public async Task<Outcome<bool>> CompleteAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid approvalOperation,
        ImmutableArray<NativeEditOutboxEntry> acceptedEffects, CancellationToken token)
    {
        var effects = acceptedEffects.ToDictionary(effect => effect.Key.OperationId);
        foreach (var entry in review.Entries)
        {
            if (entry.Change is not LibraryBatchChange.Remove { Native: { Plan.Mode: RemovalMode.CatalogAndAudio } preview })
                continue;
            var operations = entry.NativeEffects();
            for (var index = 0; index < operations.Length; index++)
            {
                var target = preview.Entries[index];
                var key = operations[index].Key.OperationId;
                if (target.Audio is not { } fingerprint || !effects.TryGetValue(key, out var effect))
                    return Pending("native-audio-delete-catalog-proof-unavailable", false);
                var proof = await store.ReadOrRecordNativeBatchAudioAsync(scope, review, approvalOperation, entry.OperationId,
                    effect, target, fingerprint, false, token).ConfigureAwait(false);
                if (proof is not Outcome<bool>.Success confirmed)
                    return Pending("native-audio-delete-batch-proof-unavailable", true);
                if (confirmed.Value)
                    continue;
                var deletion = await NativeReplicaRemoval.ApplyReviewedAudioAsync(worker, audio, effect, target, token).ConfigureAwait(false);
                if (deletion.Status != NativeLocalAudioDeletionStatus.Deleted)
                    return Pending(deletion.Code ?? "native-audio-delete-unavailable", NativeReplicaRemoval.IsRetryableAudioDeletion(deletion));
                var recorded = await store.ReadOrRecordNativeBatchAudioAsync(scope, review, approvalOperation, entry.OperationId,
                    effect, target, fingerprint, true, CancellationToken.None).ConfigureAwait(false);
                if (recorded is not Outcome<bool>.Success { Value: true })
                    return Pending("native-audio-delete-batch-proof-unavailable", true);
            }
        }
        return new Outcome<bool>.Success(true);
    }

    private static Outcome<bool> Pending(string code, bool retryable) => new Outcome<bool>.DependencyFailure(code, retryable);
}

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string NativeBatchLocalAudioProof = "NativeBatchLocalAudioProof";

    /// <summary>Requires the actual still-sealed batch and matching accepted Item before reading or saving audio readback.</summary>
    internal Task<Outcome<bool>> ReadOrRecordNativeBatchAudioAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid approvalOperation,
        Guid stageId, NativeEditOutboxEntry effect, NativeRemovalEntry target, NativeLocalAudioFingerprint fingerprint,
        bool recordVerified, CancellationToken token) =>
        OnLaneAsync(() => Transact(() =>
        {
            if (review.ReviewId is not { } reviewId || reviewId == Guid.Empty || approvalOperation == Guid.Empty || stageId == Guid.Empty ||
                effect.Key.LibraryId != scope.LibraryId || effect.Key.OriginInstanceId != scope.OriginInstanceId ||
                !WithBatchRepository(repository => NativeSealMatches(repository.Read(scope), review.Version, reviewId, approvalOperation) &&
                    repository.ReadEntries(scope, review.Version.BatchId).Any(entry => entry.OperationId == stageId &&
                        entry.Change is LibraryBatchChange.Remove { Native: { Plan.Mode: RemovalMode.CatalogAndAudio } native } &&
                        native.Entries.Any(item => item.TrackId == target.TrackId && item.Audio == fingerprint) &&
                        entry.NativeEffects().Any(intent => intent.Key.OperationId == effect.Key.OperationId &&
                            intent.StableEntityId == target.TrackId &&
                            string.Equals(effect.Approval.ApprovedIntentDigest, NativeApprovalDigest.Compute(intent), StringComparison.Ordinal)))))
                return NativeBatchAudioDenied();

            var table = database.GetCollection<BsonDocument>(NativeEditOutboxCollection);
            if (table.FindById(NativeOutboxId(effect.Key)) is not { } row || ReadNativeOutboxEntry(row) is not { } stored ||
                stored.BatchId != review.Version.BatchId || stored.ReviewId != reviewId || stored.ApprovalOperationId != approvalOperation ||
                stored.AcceptedNativeRevision != effect.AcceptedNativeRevision || stored.Readback is not { WasRemoved: true, Record: null } ||
                stored.Readback != effect.Readback || stored.Approval.ApprovedIntentDigest != effect.Approval.ApprovedIntentDigest ||
                row["DeliveryState"].AsDocument["State"].AsString != "Accepted")
                return NativeBatchAudioDenied();

            var state = row["DeliveryState"].AsDocument;
            if (!state[NativeBatchLocalAudioProof].IsNull)
                return NativeBatchAudioProofMatches(row, fingerprint) ? new Outcome<bool>.Success(true) : NativeBatchAudioDenied();
            if (!recordVerified)
                return new Outcome<bool>.Success(false);

            state[NativeBatchLocalAudioProof] = WriteNativeBatchAudioProof(fingerprint);
            return table.Update(row) ? new Outcome<bool>.Success(true) :
                new Outcome<bool>.DependencyFailure("native-audio-delete-batch-proof-write-failed", true);
        }, token), token);

    private static BsonDocument WriteNativeBatchAudioProof(NativeLocalAudioFingerprint proof) => new()
    {
        ["RelativePath"] = proof.RelativePath,
        ["Length"] = proof.Length,
        ["Sha256"] = proof.Sha256,
        ["FileIdentity"] = proof.FileIdentity
    };

    private static bool NativeBatchAudioProofMatches(BsonDocument row, NativeLocalAudioFingerprint proof) =>
        row["DeliveryState"].AsDocument[NativeBatchLocalAudioProof] is { IsDocument: true } stored &&
        stored.AsDocument.Equals(WriteNativeBatchAudioProof(proof));

    private static Outcome<bool> NativeBatchAudioDenied() => new Outcome<bool>.Conflict("native-audio-delete-batch-proof-mismatch", null);
}
