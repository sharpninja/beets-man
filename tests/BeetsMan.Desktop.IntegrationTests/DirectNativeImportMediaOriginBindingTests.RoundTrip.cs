using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Oracle = BeetsMan.Testing.NativeImportReplicaMediaAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Records the first stock generation at the recipient before the source replaces it at the same path.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track depends on a genuine earlier playable receipt.</remarks>
    private static async Task<Guid> ReceiveFirstDirectImportGenerationAsync(MediaStoreFixture actor, MediaEndpoints endpoints,
        LiteDbDesktopPlaylistStore source, LiteDbDesktopPlaylistStore target, NativeImportSourceResult imported, byte[] original,
        CancellationToken token)
    {
        var path = Assert.Single(imported.Files).RelativePath;
        await PullDirectImportMetadataAsync(endpoints, source, target, token);
        var job = Assert.Single(MediaSuccess(await target.ReadPendingDirectImportMediaAsync(actor.Target, token)));
        var item = Assert.Single(Assert.Single(job.Offer.Approval.Manifest.Files).StableItemIds);
        var targetCatalog = new DirectPeerCatalogTarget(actor.Agreement, actor.TargetCatalog);
        Assert.Equal(TrackAvailability.Pending, target.ReadDirectNativeMediaAvailability(targetCatalog, item, path).Availability);
        var former = MediaSuccess(await PullDirectImportAudioAsync(actor, endpoints, source, target, job, false, token));
        Assert.Equal(NativeReplicaMediaStatus.Complete, former.Status);
        Assert.Equal(HashDirectImportGeneration(original), former.Sha256);
        Assert.True(MediaSuccess(await target.CompleteDirectImportMediaCleanupAsync(job.Offer.FileRequest, actor.Target, actor.Source, token)));
        await VerifyPlayableDirectImportGenerationAsync(actor, target, item, path, original, true, token);
        return item;
    }

    /// <summary>Reopens both stores and verifies the exact replacement progresses from pending to local playback.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track and ac-durable-reconciliation preserve the local predecessor while an equal-length generation is verified.</remarks>
    private static async Task VerifyDirectImportReplacementRoundTripAsync(MediaStoreFixture actor, MediaEndpoints endpoints, Guid item,
        NativeImportSourceResult replaced, byte[] original, byte[] replacement, string termsDigest, CancellationToken token)
    {
        var path = Assert.Single(replaced.Files).RelativePath;
        var targetCatalog = new DirectPeerCatalogTarget(actor.Agreement, actor.TargetCatalog);
        var resident = Path.Combine(actor.TargetRoot, path);
        var expectedDigest = HashDirectImportGeneration(replacement);
        Assert.Equal(original.Length, replacement.Length);
        DirectNativeImportMediaOffer expected;
        using (var source = actor.OpenSource())
        using (var target = actor.OpenTarget())
        {
            var liveEndpoints = endpoints with { SenderJournal = new(source, TimeProvider.System), ReceiverJournal = new(target, TimeProvider.System) };
            await PullDirectImportMetadataAsync(liveEndpoints, source, target, token);
            var job = Assert.Single(MediaSuccess(await target.ReadPendingDirectImportMediaAsync(actor.Target, token)));
            Assert.Equal(actor.Source.InstanceId, job.Source.InstanceId);
            Assert.Equal(actor.Source.SubjectPublicKeyInfo.ToArray(), job.Source.SubjectPublicKeyInfo.ToArray());
            Assert.False(job.CleanupOnly);
            expected = job.Offer;
            var file = Assert.Single(expected.Approval.Manifest.Files);
            Assert.Equal(item, Assert.Single(file.StableItemIds));
            Assert.Equal((path, (long)replacement.Length, expectedDigest), (file.RelativePath, file.Length, file.Sha256));
            await VerifyPendingDirectGenerationAsync(actor, target, targetCatalog, item, path, original, token);
            Assert.IsType<Outcome<NativeReplicaMediaReadback>.Cancelled>(
                await PullDirectImportAudioAsync(actor, liveEndpoints, source, target, job, true, token));
            var receiver = new DirectNativeImportMediaReceiver(target, expected);
            var checkpoint = MediaSuccess(await receiver.ReadFileAsync(expected.FileRequest, actor.Target, actor.Source, token)).Checkpoint;
            Assert.Equal(NativeReplicaMedia.RangeBytes, checkpoint.VerifiedBytes);
            Assert.Equal(HashDirectImportGeneration(replacement.AsSpan(0, NativeReplicaMedia.RangeBytes)), checkpoint.PrefixSha256);
            Assert.Equal(original, await File.ReadAllBytesAsync(resident, token));
            await VerifyPendingDirectGenerationAsync(actor, target, targetCatalog, item, path, original, token);
        }

        using (var source = actor.OpenSource())
        using (var target = actor.OpenTarget())
        {
            var liveEndpoints = endpoints with { SenderJournal = new(source, TimeProvider.System), ReceiverJournal = new(target, TimeProvider.System) };
            var job = Assert.Single(MediaSuccess(await target.ReadPendingDirectImportMediaAsync(actor.Target, token)));
            Assert.Equal(expected.FileRequest, job.Offer.FileRequest);
            await VerifyPendingDirectGenerationAsync(actor, target, targetCatalog, item, path, original, token);
            var completed = MediaSuccess(await PullDirectImportAudioAsync(actor, liveEndpoints, source, target, job, false, token));
            Assert.Equal((NativeReplicaMediaStatus.Complete, (long)replacement.Length, expectedDigest),
                (completed.Status, completed.VerifiedBytes, completed.Sha256));
            Assert.True(MediaSuccess(await target.CompleteDirectImportMediaCleanupAsync(expected.FileRequest, actor.Target, actor.Source, token)));
            Assert.Empty(MediaSuccess(await target.ReadPendingDirectImportMediaAsync(actor.Target, token)));
            await VerifyPlayableDirectImportGenerationAsync(actor, target, item, path, replacement, true, token);
            var revoke = Sign(endpoints.ReceiverCertificate, actor.Target.InstanceId, termsDigest, DirectPeerProofKind.Revoke);
            foreach (var journal in new[] { liveEndpoints.SenderJournal, liveEndpoints.ReceiverJournal })
                Assert.False(VerifyAccepted(await journal.RecordAsync(actor.Agreement, actor.Target, revoke, 3, token)).IsActive);
            var sender = new DirectNativeMediaSource(source, actor.SourceStage);
            Assert.Null(await sender.ReadAsync(expected.Request, expected.Approval.ApprovedManifestDigest, actor.Source, actor.Target, token));
        }

        using var reopened = actor.OpenTarget();
        Assert.Empty(MediaSuccess(await reopened.ReadPendingDirectImportMediaAsync(actor.Target, token)));
        await VerifyPlayableDirectImportGenerationAsync(actor, reopened, item, path, replacement, false, token);
    }

    /// <summary>Uses the original authenticated stock metadata exchange and preserves its exact recipient checkpoint.</summary>
    private static async Task PullDirectImportMetadataAsync(MediaEndpoints endpoints, LiteDbDesktopPlaylistStore source,
        LiteDbDesktopPlaylistStore target, CancellationToken token)
    {
        var sender = new DirectNativeMetadataReconciler(source, NewMixedStockProcess());
        var receiver = new DirectNativeMetadataReconciler(target, NewMixedStockProcess());
        var scope = Assert.Single(MediaSuccess(await receiver.ReadPendingScopesAsync(endpoints.Receiver, token))).Inbound;
        var head = MediaSuccess(await sender.ReadOutboundHeadAsync(scope, endpoints.Sender, endpoints.Receiver, token));
        var progress = MediaSuccess(await receiver.ReadInboundProgressAsync(scope, endpoints.Receiver, endpoints.Sender, token));
        Assert.True(head > progress.ThroughPosition);
        while (progress.ThroughPosition < head)
        {
            await WithPairAsync(endpoints.SenderCertificate, endpoints.ReceiverCertificate, Key(endpoints.ReceiverCertificate), Key(endpoints.SenderCertificate),
                async (server, client, wire) =>
                {
                    var offering = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, endpoints.Sender, endpoints.Receiver, wire);
                    var receiving = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, endpoints.Receiver, endpoints.Sender, wire);
                    await Task.WhenAll(offering, receiving);
                    var pull = (await receiving).PullNativeEditAsync(scope, progress.ThroughPosition, progress.LatestAcknowledgment, receiver, wire, token);
                    var request = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                    var serve = (await offering).ServeNativeEditAsync(request, sender, wire);
                    try { await pull; }
                    finally { await client.DisposeAsync(); }
                    await serve;
                    return true;
                }, token);
            var next = MediaSuccess(await receiver.ReadInboundProgressAsync(scope, endpoints.Receiver, endpoints.Sender, token));
            Assert.Equal(progress.ThroughPosition + 1, next.ThroughPosition);
            progress = next;
        }
    }

    /// <summary>Uses the real receiver's persisted authority and protected publication, optionally interrupting after its first durable range.</summary>
    private static Task<Outcome<NativeReplicaMediaReadback>> PullDirectImportAudioAsync(MediaStoreFixture actor, MediaEndpoints endpoints,
        LiteDbDesktopPlaylistStore source, LiteDbDesktopPlaylistStore target, DirectNativeImportMediaJob job, bool interrupt, CancellationToken token)
    {
        var sender = new DirectNativeMediaSource(source, actor.SourceStage);
        var receiver = new DirectNativeImportMediaReceiver(target, job.Offer);
        IDirectNativeMediaReceiver selected = interrupt ? new CutAfterFirstOwnedRange(receiver) : receiver;
        return NativeMediaConnectionAsync(endpoints, sender,
            session => session.PullNativeMediaFileAsync(job.Offer.FileRequest, job.Offer.Approval, selected, token), token);
    }

    private static async Task VerifyPendingDirectGenerationAsync(MediaStoreFixture actor, LiteDbDesktopPlaylistStore target,
        DirectPeerCatalogTarget catalog, Guid item, string path, byte[] previous, CancellationToken token)
    {
        var current = target.ReadDirectNativeMediaAvailability(catalog, item, path);
        var receipt = MediaSuccess(await target.ReadDirectNativeReceivedAudioAsync(catalog, item, path, token));
        Oracle.VerifyReceipt(TrackAvailability.Pending,
            new(current.Availability, receipt is not null, receipt?.RelativePath, receipt?.Content.Length, receipt?.Content.Digest, null),
            HashDirectImportGeneration(previous), path, previous.Length);
        var playback = OpenDirectImportPlayback(actor, target);
        var unavailable = Assert.IsType<Outcome<SharedPlaybackMedia>.DependencyFailure>(await playback.ResolveAsync(catalog, item, token));
        Assert.Equal("shared-media-unavailable", unavailable.Code);
        Assert.Equal(previous, await File.ReadAllBytesAsync(Path.Combine(actor.TargetRoot, path), token));
    }

    /// <summary>Verifies the approved direct-import generation is playable from its exact local file.</summary>
    /// <remarks>2026-12-26: FR-LIBRARYREPLICA-001#ac-native-pending-track normalizes the portable wire path for comparison with the native playback path while still verifying the bytes and history decision.</remarks>
    private static async Task VerifyPlayableDirectImportGenerationAsync(MediaStoreFixture actor, LiteDbDesktopPlaylistStore target,
        Guid item, string path, byte[] verified, bool recordHistory, CancellationToken token)
    {
        var catalog = new DirectPeerCatalogTarget(actor.Agreement, actor.TargetCatalog);
        var current = target.ReadDirectNativeMediaAvailability(catalog, item, path);
        var receipt = MediaSuccess(await target.ReadDirectNativeReceivedAudioAsync(catalog, item, path, token));
        Oracle.VerifyReceipt(TrackAvailability.Downloaded,
            new(current.Availability, receipt is not null, receipt?.RelativePath, receipt?.Content.Length, receipt?.Content.Digest, null),
            HashDirectImportGeneration(verified), path, verified.Length);
        var playback = MediaSuccess(await OpenDirectImportPlayback(actor, target).ResolveAsync(catalog, item, token));
        // FR-LIBRARYREPLICA-001#ac-native-pending-track: convert the portable wire path to the local filesystem form.
        Assert.Equal(Path.GetFullPath(Path.Combine(actor.TargetRoot, path)), playback.LocalPath);
        Assert.Equal(recordHistory, playback.RecordHistory);
        Assert.Equal(verified, await File.ReadAllBytesAsync(playback.LocalPath, token));
    }

    private static DirectCatalogPlayback OpenDirectImportPlayback(MediaStoreFixture actor, LiteDbDesktopPlaylistStore target) =>
        new(target, new(target, actor.Library, actor.TargetRoot, () => true), actor.TargetRoot, new DirectNativeCatalogViews(target, NewMixedStockProcess()));

    private static string HashDirectImportGeneration(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}

