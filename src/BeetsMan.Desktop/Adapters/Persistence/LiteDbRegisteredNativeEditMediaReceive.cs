using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Resolves current drive generation, recipient authority, and exact durable prefix for Registered edit media.</summary>
internal sealed record RegisteredEditMediaFileAdmission(string MusicRoot, NativeApprovedReplicaMedia Approval,
    NativeReplicaMediaCheckpoint Checkpoint, NativeImportMediaDestination Destination);

public sealed partial class LiteDbDesktopPlaylistStore
{
    internal Task<Outcome<RegisteredEditMediaFileAdmission>> ReadRegisteredEditMediaFileAsync(RegisteredNativeEditAuthority requested,
        RegisteredNativeEditMediaReference reference, NativeApprovedReplicaMedia approval, CancellationToken token) =>
        OnLaneAsync(() => Transact<RegisteredEditMediaFileAdmission>(() =>
        {
            var checkedScope = CheckRegisteredNativeEditAuthority(requested);
            if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredEditMediaFileAdmission>(checkedScope);
            var generation = FindRegisteredEditMediaGeneration(authority, reference);
            var key = RegisteredEditMediaFileKey(approval);
            return generation is not null && ReadImportMediaCheckpoint(generation, key) is { } checkpoint
                ? new Outcome<RegisteredEditMediaFileAdmission>.Success(new(authority.Binding.MusicRoot, approval, checkpoint,
                    new(ReadNativeImportPredecessor(generation))))
                : RegisteredMediaGenerationChanged<RegisteredEditMediaFileAdmission>(authority.Position);
        }, token), token);

    /// <summary>Advances a flushed range only under the current Registered native generation and original approval.</summary>
    internal Task<Outcome<NativeReplicaMediaCheckpoint>> SaveRegisteredEditMediaCheckpointAsync(RegisteredNativeEditAuthority requested,
        RegisteredNativeEditMediaReference reference, NativeReplicaMediaCheckpoint expected, NativeReplicaMediaCheckpoint next, CancellationToken token) =>
        OnLaneAsync(() => Transact<NativeReplicaMediaCheckpoint>(() =>
        {
            var checkedScope = CheckRegisteredNativeEditAuthority(requested);
            if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, NativeReplicaMediaCheckpoint>(checkedScope);
            var generation = FindRegisteredEditMediaGeneration(authority, reference);
            if (generation is null || ReadImportMediaCheckpoint(generation, expected.File) is not { } current)
                return RegisteredMediaGenerationChanged<NativeReplicaMediaCheckpoint>(authority.Position);
            if (expected.File != next.File || !RegisteredNativeEditMediaProtocol.IsOffset(reference, expected.VerifiedBytes) ||
                next.VerifiedBytes != expected.VerifiedBytes + Math.Min(NativeReplicaMedia.RangeBytes, reference.Media.Length - expected.VerifiedBytes) ||
                !NativeReplicaMedia.IsDigest(next.PrefixSha256) ||
                next.VerifiedBytes == reference.Media.Length && !string.Equals(reference.Media.Sha256, next.PrefixSha256, StringComparison.Ordinal))
                return new Outcome<NativeReplicaMediaCheckpoint>.Invalid([new("registered-edit-media-checkpoint-invalid")]);
            if (current == next)
                return new Outcome<NativeReplicaMediaCheckpoint>.Success(current);
            if (current != expected || RegisteredRevocationText(generation, "State", "Available"))
                return RegisteredMediaGenerationChanged<NativeReplicaMediaCheckpoint>(current.VerifiedBytes);
            generation["VerifiedBytes"] = next.VerifiedBytes;
            generation["VerifiedPrefixDigest"] = next.PrefixSha256;
            return PendingRecords().Update(generation) ? new Outcome<NativeReplicaMediaCheckpoint>.Success(next)
                : RegisteredMediaGenerationChanged<NativeReplicaMediaCheckpoint>(current.VerifiedBytes);
        }, token), token);

    /// <summary>Publishes only the current authorized generation and commits its independent file observation.</summary>
    internal Task<Outcome<NativeReplicaMediaReadback>> CommitRegisteredEditMediaFileAsync(RegisteredNativeEditAuthority requested,
        RegisteredNativeEditMediaReference reference, NativeReplicaMediaFile file, NativeReplicaMediaCheckpoint expected,
        Func<string, NativeImportMediaDestination, NativeReplicaMediaReadback> publish, CancellationToken token) =>
        OnLaneAsync(() => Transact<NativeReplicaMediaReadback>(() =>
        {
            var checkedScope = CheckRegisteredNativeEditAuthority(requested);
            if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, NativeReplicaMediaReadback>(checkedScope);
            var generation = FindRegisteredEditMediaGeneration(authority, reference);
            if (generation is null || ReadImportMediaCheckpoint(generation, expected.File) is not { } current || current != expected)
                return RegisteredMediaGenerationChanged<NativeReplicaMediaReadback>(authority.Position);
            token.ThrowIfCancellationRequested();
            var observed = publish(authority.Binding.MusicRoot, new(ReadNativeImportPredecessor(generation)));
            return RecordImportMediaReadback(generation, file, current, observed);
        }, token), token);

    /// <summary>Retries safe cleanup only after the exact current generation already has verified playback bytes.</summary>
    internal Task<Outcome<bool>> CompleteRegisteredEditMediaCleanupAsync(RegisteredNativeEditAuthority requested,
        RegisteredNativeEditMediaReference reference, NativeApprovedReplicaMedia approval, CancellationToken token) =>
        OnLaneAsync(() => Transact<bool>(() =>
        {
            var checkedScope = CheckRegisteredNativeEditAuthority(requested);
            if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, bool>(checkedScope);
            var generation = FindRegisteredEditMediaGeneration(authority, reference);
            if (generation is null || !RegisteredRevocationText(generation, "State", "Available"))
                return RegisteredMediaGenerationChanged<bool>(authority.Position);
            if (ReadNativeImportPredecessor(generation) is not { } predecessor ||
                generation["CleanupComplete"].IsBoolean && generation["CleanupComplete"].AsBoolean)
                return new Outcome<bool>.Success(true);
            var file = approval.Manifest.Files[0];
            if (NativeReplicaMediaOwner.Preview(authority.Binding.MusicRoot, approval, file.FileId).Status != NativeReplicaMediaStatus.Reused)
                return new Outcome<bool>.Conflict("registered-edit-media-replacement-unverified", authority.Position);
            var cleaned = NativeReplicaMediaOwner.CompleteImportedAsync(authority.Binding.MusicRoot, RegisteredEditMediaFileKey(approval), file,
                predecessor, token).GetAwaiter().GetResult();
            if (cleaned is not Outcome<bool>.Success { Value: true })
                return cleaned;
            generation["CleanupComplete"] = true;
            return PendingRecords().Update(generation) ? new Outcome<bool>.Success(true)
                : new Outcome<bool>.DependencyFailure("registered-edit-media-cleanup-receipt-unavailable", true);
        }, token), token);

    /// <summary>Permits only the latest exact physical generation under the already selected Registered catalog.</summary>
    private BsonDocument? FindRegisteredEditMediaGeneration(RegisteredNativeEditAuthority authority, RegisteredNativeEditMediaReference reference)
    {
        var work = PendingRecords().FindById(RegisteredEditMediaWorkId(authority, reference, RegisteredEditReceiveKind));
        if (ReadRegisteredEditMediaWork(work, authority, RegisteredEditReceiveKind) != reference || reference.Metadata.HostPosition > authority.Position)
            return null;
        var binding = authority.Binding;
        var row = PendingRecords().FindById(NativeImportAudioGenerationId(binding.LocalCatalogId, binding.LibraryId, reference.StableItemId));
        return row is not null && RegisteredRevocationText(row, "CommandType", NativeImportAudioGenerationCommand) &&
            RegisteredRevocationText(row, "Route", RegisteredImportAudio) && row["Position"].IsInt64 &&
            row["Position"].AsInt64 == reference.Metadata.HostPosition && NativeBaselineGuid(row["StableEntityId"], reference.StableItemId) &&
            NativeBaselineGuid(row["LibraryId"], binding.LibraryId) && NativeBaselineGuid(row["LocalCatalogId"], binding.LocalCatalogId) &&
            NativeBaselineGuid(row["AgreementId"], authority.Access.Enrollment.AgreementId) &&
            NativeBaselineGuid(row["OriginInstanceId"], reference.Metadata.OriginInstanceId) &&
            NativeBaselineGuid(row["OperationId"], reference.Metadata.OperationId) &&
            row["MusicRoot"].IsString && SameAudioRoot(row["MusicRoot"].AsString, binding.MusicRoot) &&
            ReadNativeImportedMedia(row["Media"]) == reference.Media ? row : null;
    }

    private static NativeReplicaMediaFileKey RegisteredEditMediaFileKey(NativeApprovedReplicaMedia approval) =>
        new(approval.Manifest.Scope, approval.ApprovedManifestDigest, approval.Manifest.Files[0].FileId);

    private static Outcome<T> RegisteredMediaGenerationChanged<T>(long position) =>
        new Outcome<T>.Conflict("registered-edit-media-generation-changed", position);
}
