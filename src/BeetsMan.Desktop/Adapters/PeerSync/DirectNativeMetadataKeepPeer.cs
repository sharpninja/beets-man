using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Applies an explicitly reviewed peer value through the recipient's own native worker and durable transaction.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation verifies ownership under a new local operation before releasing the original position.</remarks>
internal sealed class DirectNativeMetadataKeepPeer(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker) : IDirectNativeMetadataConflictResolver
{
    /// <inheritdoc />
    public async Task<Outcome<DirectNativeMetadataResolutionReceipt>> KeepPeerAsync(KeepDirectNativePeerMetadata command,
        Guid localInstanceId, CancellationToken token)
    {
        var admitted = await store.PrepareDirectNativeKeepPeerAsync(command, localInstanceId, token).ConfigureAwait(false);
        if (admitted is not Outcome<DirectNativeKeepPeerAdmission>.Success { Value: var lease })
            return Forward(admitted);
        if (lease.Receipt is { } replay)
            return new Outcome<DirectNativeMetadataResolutionReceipt>.Success(replay);
        if (lease.Approval is not { } approval)
            return Dependency("direct-native-resolution-approval-unavailable", false);

        var locations = new NativeLibraryLocations(lease.Binding.ConfigPath, lease.Binding.CatalogPath, lease.Binding.MusicRoot);
        var readback = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadOutcome, locations, approval), token).ConfigureAwait(false);
        if (readback.Status == NativeWorkerStatus.Pending)
        {
            var refreshed = await store.PrepareDirectNativeKeepPeerAsync(command, localInstanceId, token).ConfigureAwait(false);
            if (refreshed is not Outcome<DirectNativeKeepPeerAdmission>.Success { Value: var current })
                return Forward(refreshed);
            if (current.Receipt is { } accepted)
                return new Outcome<DirectNativeMetadataResolutionReceipt>.Success(accepted);
            if (current.Binding != lease.Binding || current.Approval is not { } stillApproved ||
                !string.Equals(stillApproved.ApprovedIntentDigest, approval.ApprovedIntentDigest, StringComparison.Ordinal))
                return Conflict("direct-native-conflict-review-stale");
            var written = await worker.ExecuteAsync(new(NativeWorkerOperation.Apply, locations, approval), token).ConfigureAwait(false);
            if (written.Status != NativeWorkerStatus.Success)
                return WorkerFailure(written);
            // A completed removal independently reopens the catalog before returning its attributed readback.
            // Without that reply, a later absence is not evidence that this operation removed the Item.
            readback = approval.Intent.Accepted is null ? written :
                await worker.ExecuteAsync(new(NativeWorkerOperation.ReadOutcome, locations, approval), token).ConfigureAwait(false);
        }
        if (readback is not { Status: NativeWorkerStatus.Success, Mutation: { } observed })
            return WorkerFailure(readback);
        var verified = new NativeApplyVerification(approval.Intent.Key, approval.ApprovedIntentDigest, observed);
        return await store.CommitDirectNativeKeepPeerAsync(command, localInstanceId, verified, CancellationToken.None).ConfigureAwait(false);
    }

    private static Outcome<DirectNativeMetadataResolutionReceipt> WorkerFailure(NativeWorkerReply reply) => reply.Status switch
    {
        NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict => Conflict(reply.Code ?? "direct-native-conflict-native-state-changed"),
        NativeWorkerStatus.Invalid or NativeWorkerStatus.Unsupported => new Outcome<DirectNativeMetadataResolutionReceipt>.Invalid(
            [new(reply.Code ?? "direct-native-resolution-unsupported")]),
        _ => Dependency(reply.Code ?? "direct-native-resolution-readback-unavailable", true)
    };

    private static Outcome<DirectNativeMetadataResolutionReceipt> Conflict(string code) =>
        new Outcome<DirectNativeMetadataResolutionReceipt>.Conflict(code, null);

    private static Outcome<DirectNativeMetadataResolutionReceipt> Dependency(string code, bool retryable) =>
        new Outcome<DirectNativeMetadataResolutionReceipt>.DependencyFailure(code, retryable);

    private static Outcome<DirectNativeMetadataResolutionReceipt> Forward(Outcome<DirectNativeKeepPeerAdmission> failure) =>
        LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectNativeKeepPeerAdmission, DirectNativeMetadataResolutionReceipt>(failure);
}
