using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.NativeReplicaAssertions;
using static BeetsMan.Testing.DirectOwnedPartialRevisionAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    private const string OtherPartialPath = "album/track.flac";
    private static readonly Guid PartialOwnerNamespace = new("ddfc6898-0ee0-4326-ba37-fa7cda360cad");
    private static readonly Guid PartialBytesNamespace = new("1517eec2-20c5-498d-be31-d05f47bc0604");

    /// <summary>Resumes the exact accepted Direct operation after a same-value native revision advance.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation verifies a durable conflict, retained partial audio and zero progress on the actual receiving repository.</remarks>
    [Fact]
    public async Task SameValueRevisionAdvanceDuringPartialReplayRequiresReview()
    {
        const string beforeTitle = "Initial";
        const string reviewedTitle = "Updated";
        const string relativePath = "single.flac";
        var reviewedPrefix = Encoding.UTF8.GetBytes(reviewedTitle.PadRight(NativeReplicaMediaSource.ChunkBytes));
        var foreignPrefix = Enumerable.Repeat((byte)24, NativeReplicaMediaSource.ChunkBytes).ToArray();
        var expectedFileDigest = MediaDigest(reviewedPrefix);
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("beets-native-partial-revision-");
        try
        {
            var actor = new MediaStoreFixture(directory, new(Guid.NewGuid(), Key(sourceCertificate)), new(Guid.NewGuid(), Key(targetCertificate)));
            var both = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, both, both);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target, [.. Enumerable.Repeat((byte)1, 32)],
                [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(2));
            var digest = DirectPeerAgreementProof.GetTermsDigest(transcript);
            var sourceApproval = Sign(sourceCertificate, actor.Source.InstanceId, digest, DirectPeerProofKind.Approve);
            var targetApproval = Sign(targetCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Approve);
            await File.WriteAllBytesAsync(Path.Combine(actor.SourceRoot, relativePath), [.. reviewedPrefix, 1, 2, 3, 4], token);
            Directory.CreateDirectory(Path.Combine(actor.SourceRoot, "album"));
            await File.WriteAllBytesAsync(Path.Combine(actor.SourceRoot, "album", "track.flac"), [.. foreignPrefix, 5, 6, 7, 8], token);
            var operation = new NativeReplicaOperationKey(actor.Library, actor.Agreement, actor.Source.InstanceId, Guid.NewGuid());
            DirectNativeEditFrame frame;
            NativeEditChannelOwner targetWorker;
            NativeEntityKey targetKey;
            ReopenedConflict beforeConflict;
            OwnedPrefix expectedAffected;
            OwnedPrefix expectedOther;
            DirectNativeMediaFileRequest fileRequest;
            DirectNativeMediaFileRequest otherRequest;
            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var endpoints = new MediaEndpoints(sourceCertificate, targetCertificate, new(source, TimeProvider.System), new(target, TimeProvider.System),
                    actor.Source, actor.Target);
                await PrepareOwnedMediaBaselineAsync(actor, source, target, endpoints, transcript, sourceApproval, targetApproval, token);
                var sourceOwner = (INativeLibraryBindingStore)source;
                var targetOwner = (INativeLibraryBindingStore)target;
                var sourceBinding = Assert.IsType<NativeLibraryBinding>(MediaSuccess(await sourceOwner.ReadNativeLibraryBindingAsync(source.StoreId, token)));
                var locations = new NativeLibraryLocations(sourceBinding.ConfigPath, sourceBinding.CatalogPath, sourceBinding.MusicRoot);
                var inspection = await new NativeBaselineTransportFixture(new string('A', 64)).ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token);
                var original = Assert.Single(inspection.Inspection!.Items, item => item.RelativeAudioPath == relativePath) with { Title = beforeTitle };
                var sourceKey = Assert.Single(MediaSuccess(await sourceOwner.ReadNativeEntityKeysAsync(actor.Library, sourceBinding.LocalCatalogId, token)),
                    key => key.EntityKind == NativeEntityKind.Item && key.NativeKey == original.NativeKey);
                targetKey = Assert.IsType<NativeEntityKey>(MediaSuccess(await targetOwner.ReadNativeEntityKeyAsync(actor.Library, actor.TargetCatalog,
                    NativeEntityKind.Item, sourceKey.StableEntityId, token)));
                var sourceWorker = new NativeEditChannelOwner(original);
                targetWorker = new(original with { NativeKey = targetKey.NativeKey, IdentityDigest = targetKey.NativeIdentityDigest }) { DeferApply = true };
                var recipient = new DirectNativeMetadataReconciler(target, targetWorker);
                var sender = new DirectNativeMetadataReconciler(source, sourceWorker);
                var scope = Assert.Single(MediaSuccess(await recipient.ReadPendingScopesAsync(actor.Target, token))).Inbound;
                await CommitNativeChannelAuthorEdit(source, actor.Source, sourceWorker,
                    new(1, operation, sourceBinding.LocalCatalogId, NativeEntityKind.Item, sourceKey.StableEntityId, original,
                        original with { Title = reviewedTitle }, null, sourceKey.LastObservedRevision), token);
                frame = Assert.IsType<DirectNativeEditFrame>(MediaSuccess(await sender.ReadOutboundAsync(new(scope, 1), actor.Source, actor.Target, token)));
                Assert.IsType<Outcome<DirectNativeEditAck>.DependencyFailure>(await recipient.ApplyInboundAsync(frame, actor.Target, actor.Source, token));
                var prepared = Assert.IsType<NativeApplyRecord>(MediaSuccess(await target.ReadNativeApplyAsync(operation, token)));
                Assert.Equal(NativeApplyState.Prepared, prepared.State);
                Assert.Equal(NativeApprovalDigest.Compute(prepared.Approval.Intent), prepared.Approval.ApprovedIntentDigest);
                Assert.Equal(0, targetWorker.Writes);
                var job = Assert.Single(MediaSuccess(await target.ReadPendingDirectNativeMediaAsync(actor.Target, token)));
                var baseline = Assert.IsType<NativeApprovedReplicaBaseline>(await DirectNativeMediaReceiver.ReadBaselineApprovalAsync(job, token));
                var mediaReceiver = new DirectNativeMediaReceiver(target, baseline);
                var mediaSender = new DirectNativeMediaSource(source, actor.SourceStage);
                var approved = MediaSuccess(await NativeMediaConnectionAsync(endpoints, mediaSender,
                    session => session.PullNativeMediaManifestAsync(job.Request, baseline, mediaReceiver, token), token));
                fileRequest = PartialRequest(job.Request, approved, relativePath);
                otherRequest = PartialRequest(job.Request, approved, OtherPartialPath);
                await PersistOwnedPrefixAsync(actor, mediaReceiver, approved, fileRequest, reviewedPrefix.Length, token);
                await PersistOwnedPrefixAsync(actor, mediaReceiver, approved, otherRequest, foreignPrefix.Length, token);
                expectedAffected = ExpectedOwnedPrefix(actor.TargetRoot, fileRequest, relativePath, reviewedPrefix);
                expectedOther = ExpectedOwnedPrefix(actor.TargetRoot, otherRequest, OtherPartialPath, foreignPrefix);
                var initialProgress = MediaSuccess(await recipient.ReadInboundProgressAsync(frame.Scope, actor.Target, actor.Source, token));
                beforeConflict = new ReopenedConflict(await ObserveOwnedPrefixAsync(actor, mediaReceiver, fileRequest, relativePath, token),
                    await ObserveOwnedPrefixAsync(actor, mediaReceiver, otherRequest, OtherPartialPath, token),
                    prepared.Approval.ApprovedIntentDigest, "", prepared.Approval.Intent.ExpectedNativeRevision!.Value, 0,
                    initialProgress.ThroughPosition, initialProgress.LatestAcknowledgment is not null, targetWorker.Writes);
                var binding = MediaSuccess(await target.ReadDirectNativeEditAdmissionAsync(frame, actor.Target, actor.Source, token)).Binding;
                var advanced = targetKey with { LastObservedRevision = targetKey.LastObservedRevision + 1 };
                Assert.Equal(advanced, Assert.Single(MediaSuccess(await targetOwner.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision,
                    [new(advanced, targetKey.LastObservedRevision)], token))));
            }

            targetWorker.DeferApply = false;
            using (var target = actor.OpenTarget())
            {
                var recipient = new DirectNativeMetadataReconciler(target, targetWorker);
                var held = Assert.IsType<Outcome<DirectNativeEditAck>.Conflict>(await recipient.ApplyInboundAsync(frame, actor.Target, actor.Source, token));
                Assert.Equal("direct-native-edit-conflict-held", held.Code);
                Assert.Equal(0, targetWorker.Writes);
            }
            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var recipient = new DirectNativeMetadataReconciler(target, targetWorker);
                var progress = MediaSuccess(await recipient.ReadInboundProgressAsync(frame.Scope, actor.Target, actor.Source, token));
                Assert.Null(progress.LatestAcknowledgment);
                var retained = Assert.IsType<NativeApplyRecord>(MediaSuccess(await target.ReadNativeApplyAsync(operation, token)));
                Assert.Equal(NativeApplyState.Conflict, retained.State);
                var held = Assert.IsType<NativeApplyConflict>(retained.Conflict);
                Assert.Equal(operation, held.Operation);
                Assert.Equal(NativeApprovalDigest.Compute(retained.Approval.Intent), held.ApprovedIntentDigest);
                var observed = Assert.IsType<NativeEntityRecord>(held.ObservedNative?.Record);
                Assert.Equal((targetKey.NativeKey, targetKey.NativeIdentityDigest), (observed.NativeKey, observed.IdentityDigest));
                var mediaJob = Assert.Single(MediaSuccess(await target.ReadPendingDirectNativeMediaAsync(actor.Target, token)));
                var reopenedBaseline = Assert.IsType<NativeApprovedReplicaBaseline>(await DirectNativeMediaReceiver.ReadBaselineApprovalAsync(mediaJob, token));
                var mediaReceiver = new DirectNativeMediaReceiver(target, reopenedBaseline);
                Assert.NotNull(await new DirectNativeMediaSource(source, actor.SourceStage).ReadAsync(mediaJob.Request,
                    fileRequest.ApprovedManifestDigest, actor.Source, actor.Target, token));
                var affected = await ObserveOwnedPrefixAsync(actor, mediaReceiver, fileRequest, relativePath, token);
                var other = await ObserveOwnedPrefixAsync(actor, mediaReceiver, otherRequest, OtherPartialPath, token);
                PreservesOwnedPrefixes(beforeConflict, new(affected, other, retained.Approval.ApprovedIntentDigest, held.ApprovedIntentDigest,
                    retained.Approval.Intent.ExpectedNativeRevision!.Value, held.ObservedNativeRevision!.Value, progress.ThroughPosition,
                    progress.LatestAcknowledgment is not null, targetWorker.Writes),
                    expectedAffected, expectedOther, beforeConflict.OriginalApprovalDigest, targetKey.LastObservedRevision);
                var file = (await File.ReadAllTextAsync(affected.StagePath, token)).TrimEnd(' ');
                var fileDigest = affected.FileDigest;
                var accepted = retained.Approval.Intent;
                var expected = new Intent(1, actor.Library.ToString(), actor.TargetCatalog.ToString(), actor.Agreement.ToString(),
                    actor.Source.InstanceId.ToString(), operation.OperationId.ToString(), nameof(NativeEntityKind.Item), targetKey.StableEntityId.ToString(),
                    checked((int)targetKey.LastObservedRevision), checked((int)targetKey.NativeKey), relativePath, beforeTitle, reviewedTitle, expectedFileDigest);
                var actual = new Intent(accepted.Version, accepted.Key.LibraryId.ToString(), accepted.LocalCatalogId.ToString(), accepted.Key.AgreementId.ToString(),
                    accepted.Key.OriginInstanceId.ToString(), accepted.Key.OperationId.ToString(), accepted.TargetKind.ToString(), accepted.StableEntityId.ToString(),
                    checked((int)accepted.ExpectedNativeRevision!.Value), checked((int)accepted.Before!.NativeKey), accepted.Before.RelativeAudioPath!,
                    accepted.Before.Title, accepted.Accepted!.Title, fileDigest);
                var mapping = Assert.IsType<NativeEntityKey>(MediaSuccess(await ((INativeLibraryBindingStore)target).ReadNativeEntityKeyAsync(actor.Library,
                    actor.TargetCatalog, NativeEntityKind.Item, targetKey.StableEntityId, token)));
                PreservesPartialConflict(new(new(actual, observed.Title, checked((int)held.ObservedNativeRevision!.Value), file),
                    targetWorker.Current.Title, checked((int)mapping.LastObservedRevision), file, checked((int)progress.ThroughPosition)), expected);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static DirectNativeMediaFileRequest PartialRequest(DirectNativeMediaRequest baseline, NativeApprovedReplicaMedia media, string path)
    {
        var file = Assert.Single(media.Manifest.Files, entry => entry.RelativePath == path);
        Assert.Equal(NativeReplicaMedia.FileId(baseline.Scope, path), file.FileId);
        return new(baseline, media.ApprovedManifestDigest, file.FileId);
    }

    private static async Task PersistOwnedPrefixAsync(MediaStoreFixture actor, DirectNativeMediaReceiver receiver,
        NativeApprovedReplicaMedia approved, DirectNativeMediaFileRequest request, int length, CancellationToken token)
    {
        var admission = MediaSuccess(await receiver.ReadFileAsync(request, actor.Target, actor.Source, token));
        var opened = await NativeReplicaMediaOwner.OpenStageAsync(admission.ApprovedRoot, approved, admission.Checkpoint, token);
        using var stage = Assert.IsType<NativeReplicaMediaStage>(opened.Stage);
        using var sender = await NativeReplicaMediaOwner.OpenSourceAsync(actor.SourceRoot, approved, request.FileId, token);
        var prefix = await sender.ReadAsync(request.Key, 0, length, token);
        var saved = await stage.AppendAsync(prefix, token);
        Assert.Equal(saved, MediaSuccess(await receiver.SaveCheckpointAsync(request, admission.Checkpoint, saved, actor.Target, actor.Source, token)));
    }

    private static async Task<OwnedPrefix> ObserveOwnedPrefixAsync(MediaStoreFixture actor, DirectNativeMediaReceiver receiver,
        DirectNativeMediaFileRequest request, string path, CancellationToken token)
    {
        var retained = MediaSuccess(await receiver.ReadFileAsync(request, actor.Target, actor.Source, token));
        var (stage, marker) = OwnedPartialPaths(retained.ApprovedRoot, path);
        var owner = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(marker, token), NativeReplicaMediaJson.Default.NativeReplicaMediaFileKey)!;
        Assert.True(NativeReplicaMediaOwner.OwnsStage(retained.ApprovedRoot, path, request.Key));
        var bytes = await File.ReadAllBytesAsync(stage, token);
        return new(retained.Checkpoint.File, path, stage, marker, owner, retained.Checkpoint.VerifiedBytes, bytes.LongLength,
            retained.Checkpoint.PrefixSha256, MediaDigest(bytes), File.Exists(Path.Combine(retained.ApprovedRoot, path)));
    }

    private static OwnedPrefix ExpectedOwnedPrefix(string root, DirectNativeMediaFileRequest request, string path, byte[] bytes)
    {
        var (stage, marker) = OwnedPartialPaths(root, path);
        var digest = MediaDigest(bytes);
        return new(request.Key, path, stage, marker, request.Key, bytes.LongLength, bytes.LongLength, digest, digest, false);
    }

    private static (string Stage, string Marker) OwnedPartialPaths(string root, string path)
    {
        var slot = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())).AsSpan(0, 16), bigEndian: true);
        return (Path.Combine(root, ".beetsman-peer", $"{PartialBytesNamespace:N}-{slot:N}.part"),
            Path.Combine(root, ".beetsman-peer", $"{PartialOwnerNamespace:N}-{slot:N}.part"));
    }
}
