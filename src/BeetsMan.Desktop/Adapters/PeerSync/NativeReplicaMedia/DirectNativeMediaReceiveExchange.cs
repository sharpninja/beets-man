using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

public sealed partial class DirectPeerPairingSession
{
    private static readonly StringComparison NativeMediaRootComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Receives or reuses one media file for an admitted metadata baseline and persists its owning result.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume uses a current authenticated scope, the saved verified prefix and exact destination readback.</remarks>
    internal async Task<Outcome<NativeReplicaMediaReadback>> PullNativeMediaFileAsync(DirectNativeMediaFileRequest request,
        NativeApprovedReplicaMedia approval, IDirectNativeMediaReceiver receiver, CancellationToken token)
    {
        try
        {
            if (request.Baseline.Scope.Baseline.OriginInstanceId != Peer.InstanceId || !NativeReplicaMedia.IsApproved(approval) ||
                request.Baseline.Scope != approval.Manifest.Scope || !string.Equals(request.ApprovedManifestDigest, approval.ApprovedManifestDigest, StringComparison.Ordinal) ||
                approval.Manifest.Files.FirstOrDefault(file => file.FileId == request.FileId) is not { } file)
                return MediaInvalid<NativeReplicaMediaReadback>("native-media-approval-mismatch");
            var admitted = await receiver.ReadFileAsync(request, local, Peer, token).ConfigureAwait(false);
            if (admitted is not Outcome<DirectNativeMediaFileAdmission>.Success { Value: var initial })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectNativeMediaFileAdmission, NativeReplicaMediaReadback>(admitted);
            if (!ValidNativeMediaAdmission(request, file, initial))
                return MediaInvalid<NativeReplicaMediaReadback>("native-media-checkpoint-invalid");

            var preview = PreviewNativeMedia(initial.ApprovedRoot, request, approval, initial.Import);
            if (preview.Status != NativeReplicaMediaStatus.Missing)
                return await CommitNativeMediaPreviewAsync(receiver, request, approval, file, initial, token).ConfigureAwait(false);

            if (initial.Checkpoint.VerifiedBytes < file.Length)
            {
                var ready = await OpenNativeMediaFileAsync(request, token).ConfigureAwait(false);
                if (ready.File != request.Key || ready.Length != file.Length || !string.Equals(ready.Sha256, file.Sha256, StringComparison.Ordinal))
                    return new Outcome<NativeReplicaMediaReadback>.Conflict("native-media-source-file-changed", null);
            }
            return await StageNativeMediaFileAsync(receiver, request, approval, file, initial, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new Outcome<NativeReplicaMediaReadback>.Cancelled(); }
        catch (InvalidDataException) { return MediaInvalid<NativeReplicaMediaReadback>("native-media-file-exchange-invalid"); }
        catch (IOException) { return new Outcome<NativeReplicaMediaReadback>.DependencyFailure("native-media-exchange-unavailable", true); }
    }

    /// <summary>Rechecks the persisted receiver grant before opening the exact private prefix and publishing the completed file.</summary>
    private async Task<Outcome<NativeReplicaMediaReadback>> StageNativeMediaFileAsync(IDirectNativeMediaReceiver receiver,
        DirectNativeMediaFileRequest request, NativeApprovedReplicaMedia approval, NativeReplicaMediaFile file,
        DirectNativeMediaFileAdmission admitted, CancellationToken token)
    {
        var current = await VerifyNativeMediaAdmissionAsync(receiver, request, admitted, token).ConfigureAwait(false);
        if (current is not Outcome<DirectNativeMediaFileAdmission>.Success)
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectNativeMediaFileAdmission, NativeReplicaMediaReadback>(current);
        var opened = admitted.Import is { } imported
            ? await NativeReplicaMediaOwner.OpenImportedStageAsync(admitted.ApprovedRoot, approval, admitted.Checkpoint, imported, token).ConfigureAwait(false)
            : await NativeReplicaMediaOwner.OpenStageAsync(admitted.ApprovedRoot, approval, admitted.Checkpoint, token).ConfigureAwait(false);
        if (opened.Stage is not { } stage)
        {
            if (opened.Readback.Status == NativeReplicaMediaStatus.Reused ||
                string.Equals(opened.Readback.Code, "native-media-destination-conflict", StringComparison.Ordinal))
                return await CommitNativeMediaPreviewAsync(receiver, request, approval, file, admitted, token).ConfigureAwait(false);
            return NativeMediaStageResult(opened.Readback);
        }

        using (stage)
        {
            var resumed = await ReceiveNativeMediaRangesAsync(receiver, request, file, admitted, stage, token).ConfigureAwait(false);
            if (resumed is not Outcome<NativeReplicaMediaCheckpoint>.Success { Value: var checkpoint })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeReplicaMediaCheckpoint, NativeReplicaMediaReadback>(resumed);
            return await CommitNativeMediaFileAsync(receiver, request, file, admitted with { Checkpoint = checkpoint },
                _ => stage.Publish(checkpoint, token), token).ConfigureAwait(false);
        }
    }

    /// <summary>Checks consent and the previous durable offset before asking for, flushing or acknowledging each range.</summary>
    private async Task<Outcome<NativeReplicaMediaCheckpoint>> ReceiveNativeMediaRangesAsync(IDirectNativeMediaReceiver receiver,
        DirectNativeMediaFileRequest request, NativeReplicaMediaFile file, DirectNativeMediaFileAdmission admitted,
        NativeReplicaMediaStage stage, CancellationToken token)
    {
        while (admitted.Checkpoint.VerifiedBytes < file.Length)
        {
            var expected = admitted.Checkpoint;
            if (stage.Checkpoint != expected || expected.VerifiedBytes % DirectNativeMediaWire.ChunkBytes != 0)
                return new Outcome<NativeReplicaMediaCheckpoint>.Conflict("native-media-checkpoint-changed", expected.VerifiedBytes);
            var current = await VerifyNativeMediaAdmissionAsync(receiver, request, admitted, token).ConfigureAwait(false);
            if (current is not Outcome<DirectNativeMediaFileAdmission>.Success)
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectNativeMediaFileAdmission, NativeReplicaMediaCheckpoint>(current);
            var range = await ReadNativeMediaRangeAsync(request, file, expected.VerifiedBytes, token).ConfigureAwait(false);
            current = await VerifyNativeMediaAdmissionAsync(receiver, request, admitted, token).ConfigureAwait(false);
            if (current is not Outcome<DirectNativeMediaFileAdmission>.Success)
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectNativeMediaFileAdmission, NativeReplicaMediaCheckpoint>(current);
            var next = await stage.AppendAsync(range, token).ConfigureAwait(false);
            var saved = await receiver.SaveCheckpointAsync(request, expected, next, local, Peer, token).ConfigureAwait(false);
            if (saved is not Outcome<NativeReplicaMediaCheckpoint>.Success { Value: var durable }) return saved;
            if (durable != next)
                return new Outcome<NativeReplicaMediaCheckpoint>.Conflict("native-media-checkpoint-changed", durable.VerifiedBytes);
            admitted = admitted with { Checkpoint = durable };
        }
        return new Outcome<NativeReplicaMediaCheckpoint>.Success(admitted.Checkpoint);
    }

    /// <summary>Checks that the live receiver authority still owns the same approved root and durable checkpoint.</summary>
    private async Task<Outcome<DirectNativeMediaFileAdmission>> VerifyNativeMediaAdmissionAsync(IDirectNativeMediaReceiver receiver,
        DirectNativeMediaFileRequest request, DirectNativeMediaFileAdmission expected, CancellationToken token)
    {
        var current = await receiver.ReadFileAsync(request, local, Peer, token).ConfigureAwait(false);
        if (current is Outcome<DirectNativeMediaFileAdmission>.Success { Value: var observed } &&
            (!SameNativeMediaRoot(expected.ApprovedRoot, observed.ApprovedRoot) || observed.Checkpoint != expected.Checkpoint ||
                observed.Import != expected.Import))
            return new Outcome<DirectNativeMediaFileAdmission>.Conflict("native-media-checkpoint-changed", observed.Checkpoint.VerifiedBytes);
        return current;
    }

    private Task<Outcome<NativeReplicaMediaReadback>> CommitNativeMediaPreviewAsync(IDirectNativeMediaReceiver receiver,
        DirectNativeMediaFileRequest request, NativeApprovedReplicaMedia approval, NativeReplicaMediaFile file,
        DirectNativeMediaFileAdmission expected, CancellationToken token) => CommitNativeMediaFileAsync(receiver, request, file, expected,
            root => PreviewNativeMedia(root, request, approval, expected.Import), token);

    /// <summary>Checks the actual destination and any specifically approved local predecessor.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume preserves baseline conflict rules while admitting owned replacement imports.</remarks>
    private static NativeReplicaMediaReadback PreviewNativeMedia(string root, DirectNativeMediaFileRequest request,
        NativeApprovedReplicaMedia approval, NativeImportMediaDestination? imported) => imported is null
        ? NativeReplicaMediaOwner.Preview(root, approval, request.FileId)
        : NativeReplicaMediaOwner.PreviewImported(root, approval, request.FileId, imported);

    /// <summary>Verifies the published or reused receipt and performs the filesystem check within the live owner lane.</summary>
    private async Task<Outcome<NativeReplicaMediaReadback>> CommitNativeMediaFileAsync(IDirectNativeMediaReceiver receiver,
        DirectNativeMediaFileRequest request, NativeReplicaMediaFile file, DirectNativeMediaFileAdmission expected,
        Func<string, NativeReplicaMediaReadback> readOwner, CancellationToken token)
    {
        var committed = await receiver.CommitFileAsync(request, expected.Checkpoint, local, Peer, root =>
            SameNativeMediaRoot(root, expected.ApprovedRoot) ? readOwner(root) :
                new NativeReplicaMediaReadback(request.Key, NativeReplicaMediaStatus.Conflict, 0, null, "native-media-root-changed"), token).ConfigureAwait(false);
        if (committed is Outcome<NativeReplicaMediaReadback>.Success { Value: var readback } &&
            (readback.File != request.Key || readback.Status is NativeReplicaMediaStatus.Complete or NativeReplicaMediaStatus.Reused &&
                (readback.VerifiedBytes != file.Length || !string.Equals(readback.Sha256, file.Sha256, StringComparison.Ordinal))))
            return new Outcome<NativeReplicaMediaReadback>.Conflict("native-media-readback-mismatch", null);
        return committed;
    }

    private async Task<DirectNativeMediaReady> OpenNativeMediaFileAsync(DirectNativeMediaFileRequest request, CancellationToken token)
    {
        var agreement = request.Baseline.Scope.Baseline.AgreementId;
        var correlation = Guid.NewGuid();
        await channel.WriteAsync(new(DirectPeerControlKind.NativeMediaFileOpen, agreement, correlation,
            DirectNativeMediaWire.WriteFileOpen(request)), token).ConfigureAwait(false);
        return DirectNativeMediaWire.ReadFileReady(await ReadNativeMediaResponseAsync(DirectPeerControlKind.NativeMediaFileReady, agreement,
            correlation, token).ConfigureAwait(false), request.Baseline.Scope);
    }

    private async Task<NativeReplicaMediaRange> ReadNativeMediaRangeAsync(DirectNativeMediaFileRequest request, NativeReplicaMediaFile file,
        long offset, CancellationToken token)
    {
        var agreement = request.Baseline.Scope.Baseline.AgreementId;
        var correlation = Guid.NewGuid();
        var count = (int)Math.Min(DirectNativeMediaWire.ChunkBytes, file.Length - offset);
        var read = new DirectNativeMediaRead(request.Key, file.Sha256, offset, count);
        await channel.WriteAsync(new(DirectPeerControlKind.NativeMediaRead, agreement, correlation,
            DirectNativeMediaWire.WriteRead(read)), token).ConfigureAwait(false);
        return DirectNativeMediaWire.ReadRange(await ReadNativeMediaResponseAsync(DirectPeerControlKind.NativeMediaRange, agreement, correlation,
            token).ConfigureAwait(false), read);
    }

    private static Outcome<NativeReplicaMediaReadback> NativeMediaStageResult(NativeReplicaMediaReadback readback) => readback.Status switch
    {
        NativeReplicaMediaStatus.Invalid => MediaInvalid<NativeReplicaMediaReadback>(readback.Code ?? "native-media-stage-invalid"),
        NativeReplicaMediaStatus.Unavailable => new Outcome<NativeReplicaMediaReadback>.DependencyFailure(readback.Code ?? "native-media-stage-unavailable", true),
        _ => new Outcome<NativeReplicaMediaReadback>.Success(readback)
    };

    private static bool ValidNativeMediaAdmission(DirectNativeMediaFileRequest request, NativeReplicaMediaFile file,
        DirectNativeMediaFileAdmission admission) => Path.IsPathFullyQualified(admission.ApprovedRoot) && admission.Checkpoint.File == request.Key &&
        admission.Checkpoint.VerifiedBytes >= 0 && admission.Checkpoint.VerifiedBytes <= file.Length &&
        (admission.Checkpoint.VerifiedBytes == file.Length || admission.Checkpoint.VerifiedBytes % DirectNativeMediaWire.ChunkBytes == 0) &&
        NativeReplicaMedia.IsDigest(admission.Checkpoint.PrefixSha256) &&
        (admission.Checkpoint.VerifiedBytes != 0 || admission.Checkpoint == NativeReplicaMedia.Start(request.Key)) &&
        (admission.Checkpoint.VerifiedBytes != file.Length || string.Equals(admission.Checkpoint.PrefixSha256, file.Sha256, StringComparison.Ordinal));

    private static bool SameNativeMediaRoot(string first, string second) => string.Equals(first, second, NativeMediaRootComparison);
}
