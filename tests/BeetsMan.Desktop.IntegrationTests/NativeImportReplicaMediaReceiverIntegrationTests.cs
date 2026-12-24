using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Oracle = BeetsMan.Testing.NativeImportReplicaMediaAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks Direct receiver durability with real LiteDB ownership, protected files and the existing audio stage.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track and ac-baseline-resume prevent stale local playback and preserve unrelated audio.</remarks>
public sealed class NativeImportReplicaMediaReceiverIntegrationTests
{
    /// <summary>Verifies metadata before audio, exact source authority, and a receiver reopening its current generation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectAudioReceiptNeverReusesTheBaselineGeneration(bool competingFile)
    {
        using var fixture = new DirectPeerControlChannelTests();
        await fixture.VerifyReceivedImportAudioGenerationAsync(competingFile, TestContext.Current.CancellationToken);
    }
}

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Applies a scoped Direct file generation after the original metadata becomes active.</summary>
    /// <remarks>2026-12-13: TEST-LIBRARYREPLICA-001#ac-mock-then-bind uses real stored authorization and media evidence for current-generation playback.</remarks>
    internal async Task VerifyReceivedImportAudioGenerationAsync(bool competing, CancellationToken token)
    {
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        var directory = Directory.CreateTempSubdirectory("beets-import-media-receiver-");
        try
        {
            var actor = new MediaStoreFixture(directory, new(Guid.NewGuid(), Key(sourceCertificate)), new(Guid.NewGuid(), Key(targetCertificate)));
            const string path = "single.flac";
            var former = Enumerable.Repeat((byte)19, NativeReplicaMedia.RangeBytes + 13).ToArray();
            var incoming = Enumerable.Repeat((byte)23, former.Length).ToArray();
            var foreign = Enumerable.Repeat((byte)27, former.Length).ToArray();
            var digest = MediaDigest(incoming);
            var resident = Path.Combine(actor.TargetRoot, path);
            var targetCatalog = new DirectPeerCatalogTarget(actor.Agreement, actor.TargetCatalog);
            await File.WriteAllBytesAsync(Path.Combine(actor.SourceRoot, path), former, token);
            Directory.CreateDirectory(Path.Combine(actor.SourceRoot, "album"));
            await File.WriteAllBytesAsync(Path.Combine(actor.SourceRoot, "album", "track.flac"), [1, 2, 3], token);
            Guid stable;
            DirectNativeImportMediaOffer expected;
            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var endpoints = new MediaEndpoints(sourceCertificate, targetCertificate, new(source, TimeProvider.System),
                    new(target, TimeProvider.System), actor.Source, actor.Target);
                var both = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
                var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                    DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, both, both);
                var proof = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target, [.. Enumerable.Repeat((byte)6, 32)],
                    [.. Enumerable.Repeat((byte)7, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(2));
                var consent = DirectPeerAgreementProof.GetTermsDigest(proof);
                await PrepareOwnedMediaBaselineAsync(actor, source, target, endpoints, proof,
                    Sign(sourceCertificate, actor.Source.InstanceId, consent, DirectPeerProofKind.Approve),
                    Sign(targetCertificate, actor.Target.InstanceId, consent, DirectPeerProofKind.Approve), token);
                var job = Assert.Single(MediaSuccess(await target.ReadPendingDirectNativeMediaAsync(actor.Target, token)));
                var baseline = Assert.IsType<NativeApprovedReplicaBaseline>(await DirectNativeMediaReceiver.ReadBaselineApprovalAsync(job, token));
                var baselineReceiver = new DirectNativeMediaReceiver(target, baseline);
                var baselineSource = new DirectNativeMediaSource(source, actor.SourceStage);
                var media = MediaSuccess(await NativeMediaConnectionAsync(endpoints, baselineSource,
                    peer => peer.PullNativeMediaManifestAsync(job.Request, baseline, baselineReceiver, token), token));
                var originalFile = Assert.Single(media.Manifest.Files, file => string.Equals(file.RelativePath, path, StringComparison.Ordinal));
                stable = Assert.Single(originalFile.StableItemIds);
                var originalRequest = new DirectNativeMediaFileRequest(job.Request, media.ApprovedManifestDigest, originalFile.FileId);
                var published = MediaSuccess(await NativeMediaConnectionAsync(endpoints, baselineSource,
                    peer => peer.PullNativeMediaFileAsync(originalRequest, media, baselineReceiver, token), token));
                Assert.Equal(NativeReplicaMediaStatus.Complete, published.Status);
                Assert.Equal(MediaDigest(former), MediaSuccess(await target.ReadDirectNativeReceivedAudioAsync(targetCatalog, stable, path, token))?.Content.Digest);

                var sourceOwner = (INativeLibraryBindingStore)source;
                var sourceBinding = Assert.IsType<NativeLibraryBinding>(MediaSuccess(await sourceOwner.ReadNativeLibraryBindingAsync(source.StoreId, token)));
                var locations = new NativeLibraryLocations(sourceBinding.ConfigPath, sourceBinding.CatalogPath, sourceBinding.MusicRoot);
                var stock = await new NativeBaselineTransportFixture(new string('A', 64)).ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token);
                var original = Assert.Single(stock.Inspection!.Items, item => string.Equals(item.RelativeAudioPath, path, StringComparison.Ordinal));
                var sourced = Assert.IsType<NativeEntityKey>(MediaSuccess(await sourceOwner.ReadNativeEntityKeyAsync(actor.Library,
                    sourceBinding.LocalCatalogId, NativeEntityKind.Item, stable, token)));
                var received = Assert.IsType<NativeEntityKey>(MediaSuccess(await ((INativeLibraryBindingStore)target).ReadNativeEntityKeyAsync(actor.Library,
                    actor.TargetCatalog, NativeEntityKind.Item, stable, token)));
                var sender = new NativeEditChannelOwner(original);
                var receiver = new DirectNativeMetadataReconciler(target, new NativeEditChannelOwner(original with
                {
                    NativeKey = received.NativeKey, IdentityDigest = received.NativeIdentityDigest
                }));
                var scope = Assert.Single(MediaSuccess(await receiver.ReadPendingScopesAsync(actor.Target, token))).Inbound;
                var operation = new NativeReplicaOperationKey(actor.Library, actor.Agreement, actor.Source.InstanceId, Guid.NewGuid());
                await CommitNativeChannelAuthorEdit(source, actor.Source, sender, new(1, operation, sourceBinding.LocalCatalogId,
                    NativeEntityKind.Item, stable, original, original with { Title = "Revised audio" }, null, sourced.LastObservedRevision), token);
                var outbound = new DirectNativeMetadataReconciler(source, sender);
                var frame = Assert.IsType<DirectNativeEditFrame>(MediaSuccess(await outbound.ReadOutboundAsync(new(scope, 1), actor.Source, actor.Target, token)));
                frame = frame with { Delivery = frame.Delivery with { ImportMedia = new(path, incoming.Length, digest, MediaDigest(former)) } };
                var applied = MediaSuccess(await receiver.ApplyInboundAsync(frame, actor.Target, actor.Source, token));
                Assert.Equal(1, applied.Acknowledgment.Position);
                expected = Assert.IsType<DirectNativeImportMediaOffer>(DirectNativeImportMedia.Create(frame, actor.TargetCatalog));
                Assert.Equal(TrackAvailability.Pending, target.ReadDirectNativeMediaAvailability(targetCatalog, stable, path).Availability);
                Assert.Null(MediaSuccess(await target.ReadDirectNativeReceivedAudioAsync(targetCatalog, stable, path, token)));
                Assert.Equal(former, await File.ReadAllBytesAsync(resident, token));
                var changedProgress = Assert.IsType<DirectNativeReplicaProgress>(
                    MediaSuccess(await target.ReadDirectNativeReplicaProgressAsync(actor.Agreement, actor.Target, token)));
                Oracle.VerifyProgress(0, 2, changedProgress.AvailableAudioFiles, changedProgress.TotalAudioFiles);
            }

            if (competing)
                await File.WriteAllBytesAsync(resident, foreign, token);
            using (var target = actor.OpenTarget())
            {
                var job = Assert.Single(MediaSuccess(await target.ReadPendingDirectImportMediaAsync(actor.Target, token)));
                Assert.Equal(expected.FileRequest, job.Offer.FileRequest);
                var receiver = new DirectNativeImportMediaReceiver(target, job.Offer);
                var request = job.Offer.FileRequest;
                var admitted = MediaSuccess(await receiver.ReadFileAsync(request, actor.Target, actor.Source, token));
                var protection = Assert.IsType<NativeImportMediaDestination>(admitted.Import);
                Assert.Equal(MediaDigest(former), protection.Previous?.Sha256);
                Assert.IsNotType<Outcome<DirectNativeMediaFileAdmission>.Success>(
                    await receiver.ReadFileAsync(request, actor.Source, actor.Target, token));
                var file = Assert.Single(job.Offer.Approval.Manifest.Files);
                var preview = NativeReplicaMediaOwner.PreviewImported(admitted.ApprovedRoot, job.Offer.Approval, file.FileId, protection);
                if (competing)
                {
                    Assert.Equal(NativeReplicaMediaStatus.Conflict, preview.Status);
                    MediaSuccess(await receiver.CommitFileAsync(request, admitted.Checkpoint, actor.Target, actor.Source, _ => preview, token));
                    Assert.Equal(foreign, await File.ReadAllBytesAsync(resident, token));
                }
                else
                {
                    Assert.Equal(NativeReplicaMediaStatus.Missing, preview.Status);
                    var staged = await NativeReplicaMediaOwner.OpenImportedStageAsync(admitted.ApprovedRoot,
                        job.Offer.Approval, admitted.Checkpoint, protection, token);
                    using var stage = Assert.IsType<NativeReplicaMediaStage>(staged.Stage);
                    var checkpoint = admitted.Checkpoint;
                    while (checkpoint.VerifiedBytes < incoming.Length)
                    {
                        var bytes = incoming.Skip((int)checkpoint.VerifiedBytes).Take(NativeReplicaMedia.RangeBytes).ToArray();
                        var next = await stage.AppendAsync(new(request.Key, checkpoint.VerifiedBytes, [.. bytes], MediaDigest(bytes)), token);
                        checkpoint = MediaSuccess(await receiver.SaveCheckpointAsync(request, checkpoint, next, actor.Target, actor.Source, token));
                    }
                    Assert.Equal(former, await File.ReadAllBytesAsync(resident, token));
                    var final = MediaSuccess(await receiver.CommitFileAsync(request, checkpoint, actor.Target, actor.Source,
                        _ => stage.Publish(checkpoint, token), token));
                    Assert.Equal(NativeReplicaMediaStatus.Complete, final.Status);
                }
            }

            using (var target = actor.OpenTarget())
            {
                var receipt = MediaSuccess(await target.ReadDirectNativeReceivedAudioAsync(targetCatalog, stable, path, token));
                var observed = target.ReadDirectNativeMediaAvailability(targetCatalog, stable, path);
                Oracle.VerifyReceipt(competing ? TrackAvailability.Unavailable : TrackAvailability.Downloaded,
                    new(observed.Availability, receipt is not null, receipt?.RelativePath, receipt?.Content.Length, receipt?.Content.Digest,
                        competing ? MediaDigest(await File.ReadAllBytesAsync(resident, token)) : null),
                    digest, path, incoming.Length);
                var progress = Assert.IsType<DirectNativeReplicaProgress>(
                    MediaSuccess(await target.ReadDirectNativeReplicaProgressAsync(actor.Agreement, actor.Target, token)));
                Oracle.VerifyProgress(competing ? 0 : 1, 2, progress.AvailableAudioFiles, progress.TotalAudioFiles);
                if (!competing)
                {
                    Assert.True(MediaSuccess(await target.CompleteDirectImportMediaCleanupAsync(expected.FileRequest, actor.Target, actor.Source, token)));
                    Assert.Empty(MediaSuccess(await target.ReadPendingDirectImportMediaAsync(actor.Target, token)));
                }
            }
            Assert.Equal(competing ? foreign : incoming, await File.ReadAllBytesAsync(resident, token));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
