using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Replicates current Registered audio independently of ordered metadata reconciliation.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track keeps metadata visible while pending same-path audio is verified and safely replaced.</remarks>
internal sealed class RegisteredNativeEditMediaReconciler(LiteDbDesktopPlaylistStore store, HttpRegisteredNativeEditsHost host,
    Func<RegisteredNativeEditAuthority, bool>? selected, ILogger log)
{
    private readonly SemaphoreSlim lane = new(1, 1);

    internal void Continue(RegisteredNativeEditAuthority authority, CancellationToken token)
    {
        if (!token.IsCancellationRequested && lane.Wait(0))
            _ = RunAsync(authority, token);
    }

    private async Task RunAsync(RegisteredNativeEditAuthority authority, CancellationToken token)
    {
        try
        {
            await UploadPendingAsync(authority, token).ConfigureAwait(false);
            await ReceivePendingAsync(authority, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            log.LogWarning(error, "Registered native audio reconciliation stopped for {LibraryId} at {Position}.",
                authority.Binding.LibraryId, authority.Position);
        }
        finally { lane.Release(); }
    }

    private async Task UploadPendingAsync(RegisteredNativeEditAuthority authority, CancellationToken token)
    {
        if (await store.ReadRegisteredEditMediaWorkAsync(authority, author: true, token).ConfigureAwait(false) is not
            Outcome<RegisteredNativeEditMediaReference[]>.Success { Value: var pending })
            return;
        foreach (var reference in pending)
        {
            if (!IsSelected(authority)) return;
            try
            {
                if (await UploadAsync(authority, reference, token).ConfigureAwait(false))
                    _ = await store.CompleteRegisteredEditMediaWorkAsync(authority, reference, author: true, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                log.LogDebug(error, "Registered audio source for operation {OperationId} is unavailable.", reference.Metadata.OperationId);
            }
        }
    }

    private async Task<bool> UploadAsync(RegisteredNativeEditAuthority authority, RegisteredNativeEditMediaReference reference, CancellationToken token)
    {
        var approval = MediaApproval(authority, reference);
        var file = approval.Manifest.Files[0];
        var key = new NativeReplicaMediaFileKey(approval.Manifest.Scope, approval.ApprovedManifestDigest, file.FileId);
        using var source = await NativeReplicaMediaSource.OpenAsync(authority.Binding.MusicRoot, key, file, token).ConfigureAwait(false);
        for (var offset = 0L; offset < file.Length;)
        {
            if (!IsSelected(authority)) return false;
            var count = (int)Math.Min(NativeReplicaMedia.RangeBytes, file.Length - offset);
            var chunk = await source.ReadAsync(key, offset, count, token).ConfigureAwait(false);
            var uploaded = await host.UploadMediaRangeAsync(new(authority.Access, reference, offset, [.. chunk.Bytes], chunk.Sha256), token)
                .ConfigureAwait(false);
            if (uploaded is not Outcome<RegisteredNativeEditMediaProgress>.Success { Value: var progress }) return false;
            offset = progress.VerifiedBytes;
        }
        return true;
    }

    private async Task ReceivePendingAsync(RegisteredNativeEditAuthority authority, CancellationToken token)
    {
        if (await store.ReadRegisteredEditMediaWorkAsync(authority, author: false, token).ConfigureAwait(false) is not
            Outcome<RegisteredNativeEditMediaReference[]>.Success { Value: var pending })
            return;
        foreach (var reference in pending.DistinctBy(item => item.StableItemId))
        {
            if (!IsSelected(authority)) return;
            try
            {
                await ReceiveAsync(authority, reference, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                log.LogDebug(error, "Registered audio generation {OperationId} could not be verified.", reference.Metadata.OperationId);
            }
        }
    }

    private async Task ReceiveAsync(RegisteredNativeEditAuthority authority, RegisteredNativeEditMediaReference reference, CancellationToken token)
    {
        var approval = MediaApproval(authority, reference);
        var file = approval.Manifest.Files[0];
        var admitted = await store.ReadRegisteredEditMediaFileAsync(authority, reference, approval, token).ConfigureAwait(false);
        if (admitted is not Outcome<RegisteredEditMediaFileAdmission>.Success { Value: var current }) return;
        var opened = await NativeReplicaMediaOwner.OpenImportedStageAsync(current.MusicRoot, approval, current.Checkpoint,
            current.Destination, token).ConfigureAwait(false);
        if (opened.Stage is not { } stage)
        {
            if (opened.Readback.Status is NativeReplicaMediaStatus.Reused or NativeReplicaMediaStatus.Conflict)
                await CommitAsync(authority, reference, current, (root, owner) => NativeReplicaMediaOwner.PreviewImported(root, approval, file.FileId, owner),
                    token).ConfigureAwait(false);
            return;
        }

        using (stage)
        {
            var downloaded = await DownloadAsync(authority, reference, current, stage, token).ConfigureAwait(false);
            if (downloaded is not { } checkpoint) return;
            await CommitAsync(authority, reference, current with { Checkpoint = checkpoint },
                (_, _) => stage.Publish(checkpoint, token), token).ConfigureAwait(false);
        }
    }

    private async Task<NativeReplicaMediaCheckpoint?> DownloadAsync(RegisteredNativeEditAuthority authority,
        RegisteredNativeEditMediaReference reference, RegisteredEditMediaFileAdmission admitted, NativeReplicaMediaStage stage, CancellationToken token)
    {
        var checkpoint = admitted.Checkpoint;
        while (checkpoint.VerifiedBytes < reference.Media.Length)
        {
            if (!IsSelected(authority) || stage.Checkpoint != checkpoint) return null;
            var range = await host.ReadMediaRangeAsync(new(authority.Access, reference, checkpoint.VerifiedBytes), token).ConfigureAwait(false);
            if (range is not Outcome<RegisteredNativeEditMediaRange>.Success { Value: var verified }) return null;
            var current = await store.ReadRegisteredEditMediaFileAsync(authority, reference, admitted.Approval, token).ConfigureAwait(false);
            if (!IsSelected(authority) || current is not Outcome<RegisteredEditMediaFileAdmission>.Success { Value: var exact } ||
                exact != (admitted with { Checkpoint = checkpoint }))
                return null;
            var advanced = await stage.AppendAsync(new(checkpoint.File, verified.Offset, [.. verified.Bytes], verified.Sha256), token).ConfigureAwait(false);
            var saved = await store.SaveRegisteredEditMediaCheckpointAsync(authority, reference, checkpoint, advanced, token).ConfigureAwait(false);
            if (saved is not Outcome<NativeReplicaMediaCheckpoint>.Success { Value: var next } || next != advanced) return null;
            checkpoint = next;
        }
        return checkpoint;
    }

    private async Task CommitAsync(RegisteredNativeEditAuthority authority, RegisteredNativeEditMediaReference reference,
        RegisteredEditMediaFileAdmission admitted, Func<string, NativeImportMediaDestination, NativeReplicaMediaReadback> publish, CancellationToken token)
    {
        if (!IsSelected(authority) || await host.ReadMediaRangeAsync(new(authority.Access, reference, 0), token).ConfigureAwait(false) is
            not Outcome<RegisteredNativeEditMediaRange>.Success || !IsSelected(authority))
            return;
        var committed = await store.CommitRegisteredEditMediaFileAsync(authority, reference, admitted.Approval.Manifest.Files[0],
            admitted.Checkpoint, publish, token).ConfigureAwait(false);
        if (committed is not Outcome<NativeReplicaMediaReadback>.Success { Value.Status: NativeReplicaMediaStatus.Complete or NativeReplicaMediaStatus.Reused })
            return;
        if (await store.CompleteRegisteredEditMediaCleanupAsync(authority, reference, admitted.Approval, CancellationToken.None).ConfigureAwait(false) is
            Outcome<bool>.Success { Value: true })
            _ = await store.CompleteRegisteredEditMediaWorkAsync(authority, reference, author: false, CancellationToken.None).ConfigureAwait(false);
    }

    private bool IsSelected(RegisteredNativeEditAuthority authority) => selected?.Invoke(authority) ?? true;

    private static NativeApprovedReplicaMedia MediaApproval(RegisteredNativeEditAuthority authority, RegisteredNativeEditMediaReference reference)
    {
        var scope = new NativeReplicaMediaScope(new(reference.Metadata.LibraryId, authority.Access.Enrollment.AgreementId,
            reference.Metadata.OriginInstanceId, reference.Metadata.OperationId), authority.Binding.LocalCatalogId,
            authority.Access.ManifestDigest, authority.Access.LocalApprovalDigest);
        var media = reference.Media;
        var manifest = new NativeReplicaMediaManifest(1, scope,
            [new(NativeReplicaMedia.FileId(scope, media.RelativePath), media.RelativePath, media.Length, media.Sha256, [reference.StableItemId])]);
        return new(manifest, NativeReplicaMedia.ComputeDigest(manifest));
    }
}
