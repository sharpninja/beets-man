using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.PeerSync;

internal sealed partial class DirectPeerDesktopNetwork
{
    /// <summary>Resumes audio after the source acknowledges the independently verified native metadata.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume uses one authenticated exchange per file and restarts from the owning prefix.</remarks>
    private async Task ReceiveNativeAudioAsync(DirectPeerIdentityLease identity, CancellationToken token)
    {
        await ReceiveNativeImportAudioAsync(identity, token).ConfigureAwait(false);
        if (await audio.Store.ReadPendingDirectNativeMediaAsync(identity.Identity, token).ConfigureAwait(false) is not
            Outcome<IReadOnlyList<DirectNativeMediaJob>>.Success { Value: var pending })
            return;

        foreach (var job in pending)
        {
            token.ThrowIfCancellationRequested();
            NativeApprovedReplicaBaseline? baseline;
            try
            {
                baseline = await DirectNativeMediaReceiver.ReadBaselineApprovalAsync(job, token).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogDebug(failure, "The retained native audio approval could not be read. A later attempt can reopen it.");
                continue;
            }
            if (baseline is null)
                continue;
            var receiver = new DirectNativeMediaReceiver(audio.Store, baseline);
            var read = await receiver.ReadManifestAsync(job.Request, job.Local, job.Source, token).ConfigureAwait(false);
            if (read is not Outcome<NativeApprovedReplicaMedia?>.Success { Value: var manifest })
                continue;
            if (manifest is null)
                await DeliverDataAsync(identity, job.Source, async (session, wire) =>
                {
                    if (await session.PullNativeMediaManifestAsync(job.Request, baseline, receiver, wire).ConfigureAwait(false) is
                        Outcome<NativeApprovedReplicaMedia>.Success { Value: var admitted })
                        manifest = admitted;
                }, token).ConfigureAwait(false);
            if (manifest is null)
                continue;

            var approved = manifest;
            var scope = job.Request.Scope;
            var target = new DirectPeerCatalogTarget(scope.Baseline.AgreementId, scope.LocalCatalogId);
            foreach (var file in approved.Manifest.Files)
            {
                token.ThrowIfCancellationRequested();
                var existing = await audio.Store.ReadDirectNativeReceivedAudioAsync(target, file.StableItemIds[0], file.RelativePath, token).ConfigureAwait(false);
                if (existing is Outcome<DirectPeerReceivedAudio?>.Success { Value: not null })
                    continue;

                await DeliverDataAsync(identity, job.Source, (session, wire) => session.PullNativeMediaFileAsync(
                    new(job.Request, approved.ApprovedManifestDigest, file.FileId), approved, receiver, wire), token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Receives current imported audio independently of the baseline and metadata feed.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track resumes the exact accepted import and skips superseded generations.</remarks>
    private async Task ReceiveNativeImportAudioAsync(DirectPeerIdentityLease identity, CancellationToken token)
    {
        if (await audio.Store.ReadPendingDirectImportMediaAsync(identity.Identity, token).ConfigureAwait(false) is not
            Outcome<IReadOnlyList<DirectNativeImportMediaJob>>.Success { Value: var jobs })
            return;
        foreach (var job in jobs)
        {
            token.ThrowIfCancellationRequested();
            if (job.CleanupOnly)
            {
                await audio.Store.CompleteDirectImportMediaCleanupAsync(job.Offer.FileRequest, identity.Identity, job.Source, token).ConfigureAwait(false);
                continue;
            }
            var receiver = new DirectNativeImportMediaReceiver(audio.Store, job.Offer);
            await DeliverDataAsync(identity, job.Source, async (session, wire) =>
            {
                var result = await session.PullNativeMediaFileAsync(job.Offer.FileRequest, job.Offer.Approval, receiver, wire).ConfigureAwait(false);
                if (result is Outcome<NativeReplicaMediaReadback>.Success
                    { Value.Status: NativeReplicaMediaStatus.Complete or NativeReplicaMediaStatus.Reused })
                    await audio.Store.CompleteDirectImportMediaCleanupAsync(job.Offer.FileRequest, identity.Identity, job.Source, wire).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
    }
}
