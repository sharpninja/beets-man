using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Exercises the real Direct native media receipts while reopening both owner stores between ranges.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and ac-mutual-enrollment bind the scoped filesystem result to the durable native publication and authenticated peer echo.</remarks>
    [Fact]
    public async Task NativeMediaOwnedCheckpointAndMembershipSurviveRestartAndRevocation()
    {
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("beets-native-media-owned-");
        try
        {
            var actor = new MediaStoreFixture(directory, new(Guid.NewGuid(), Key(sourceCertificate)), new(Guid.NewGuid(), Key(targetCertificate)));
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1,
                DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator,
                DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target, [.. Enumerable.Repeat((byte)1, 32)],
                [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(2));
            var digest = DirectPeerAgreementProof.GetTermsDigest(transcript);
            var sourceApproval = Sign(sourceCertificate, actor.Source.InstanceId, digest, DirectPeerProofKind.Approve);
            var targetApproval = Sign(targetCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Approve);
            var audio = Enumerable.Range(0, DirectNativeMediaWire.ChunkBytes + 13).Select(index => (byte)(index % 251)).ToArray();
            Directory.CreateDirectory(Path.Combine(actor.SourceRoot, "album"));
            await File.WriteAllBytesAsync(Path.Combine(actor.SourceRoot, "album", "track.flac"), audio, token);
            await File.WriteAllBytesAsync(Path.Combine(actor.SourceRoot, "single.flac"), [1, 2, 3], token);
            await File.WriteAllBytesAsync(Path.Combine(actor.TargetRoot, "single.flac"), [1, 2, 3], token);

            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var endpoints = new MediaEndpoints(sourceCertificate, targetCertificate, new(source, TimeProvider.System), new(target, TimeProvider.System),
                    actor.Source, actor.Target);
                await PrepareOwnedMediaBaselineAsync(actor, source, target, endpoints, transcript, sourceApproval, targetApproval, token);
                var job = Assert.Single(MediaSuccess(await target.ReadPendingDirectNativeMediaAsync(actor.Target, token)));
                var baseline = Assert.IsType<NativeApprovedReplicaBaseline>(await DirectNativeMediaReceiver.ReadBaselineApprovalAsync(job, token));
                var receiver = new DirectNativeMediaReceiver(target, baseline);
                var sender = new DirectNativeMediaSource(source, actor.SourceStage);
                var approved = MediaSuccess(await NativeMediaConnectionAsync(endpoints, sender,
                    session => session.PullNativeMediaManifestAsync(job.Request, baseline, receiver, token), token));
                var offered = Assert.Single(approved.Manifest.Files, file => file.RelativePath == "album/track.flac");
                var request = new DirectNativeMediaFileRequest(job.Request, approved.ApprovedManifestDigest, offered.FileId);
                var cut = await NativeMediaConnectionAsync(endpoints, sender, session => session.PullNativeMediaFileAsync(request, approved,
                    new CutAfterFirstOwnedRange(receiver), token), token);
                Assert.IsType<Outcome<NativeReplicaMediaReadback>.Cancelled>(cut);
                var saved = MediaSuccess(await receiver.ReadFileAsync(request, actor.Target, actor.Source, token));
                Assert.Equal(DirectNativeMediaWire.ChunkBytes, saved.Checkpoint.VerifiedBytes);
                Assert.False(File.Exists(Path.Combine(actor.TargetRoot, "album", "track.flac")));
            }

            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var endpoints = new MediaEndpoints(sourceCertificate, targetCertificate, new(source, TimeProvider.System), new(target, TimeProvider.System),
                    actor.Source, actor.Target);
                var job = Assert.Single(MediaSuccess(await target.ReadPendingDirectNativeMediaAsync(actor.Target, token)));
                var baseline = Assert.IsType<NativeApprovedReplicaBaseline>(await DirectNativeMediaReceiver.ReadBaselineApprovalAsync(job, token));
                var receiver = new DirectNativeMediaReceiver(target, baseline);
                var sender = new DirectNativeMediaSource(source, actor.SourceStage);
                var approved = Assert.IsType<NativeApprovedReplicaMedia>(MediaSuccess(await receiver.ReadManifestAsync(job.Request, actor.Target, actor.Source, token)));
                foreach (var offered in approved.Manifest.Files)
                {
                    var request = new DirectNativeMediaFileRequest(job.Request, approved.ApprovedManifestDigest, offered.FileId);
                    var result = MediaSuccess(await NativeMediaConnectionAsync(endpoints, sender, session => session.PullNativeMediaFileAsync(request,
                        approved, receiver, token), token));
                    Assert.Equal(offered.RelativePath == "single.flac" ? NativeReplicaMediaStatus.Reused : NativeReplicaMediaStatus.Complete, result.Status);
                }
                Assert.Empty(MediaSuccess(await target.ReadPendingDirectNativeMediaAsync(actor.Target, token)));
                var revoke = Sign(targetCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Revoke);
                foreach (var journal in new[] { endpoints.SenderJournal, endpoints.ReceiverJournal })
                    Assert.False(VerifyAccepted(await journal.RecordAsync(actor.Agreement, actor.Target, revoke, 3, token)).IsActive);
                Assert.False(await receiver.AllowsManifestAsync(job.Request, actor.Target, actor.Source, token));
                Assert.Null(await sender.ReadAsync(job.Request, approved.ApprovedManifestDigest, actor.Source, actor.Target, token));
                var item = Assert.Single(approved.Manifest.Files, file => file.RelativePath == "album/track.flac");
                var stable = Assert.Single(item.StableItemIds);
                var selected = new DirectPeerCatalogTarget(actor.Agreement, actor.TargetCatalog);
                var catalog = Assert.IsType<SelectedDirectNativeCatalog>(MediaSuccess(await target.ReadDirectNativeCatalogAsync(selected, false, token)));
                Assert.False(catalog.IsActive);
                Assert.Equal(actor.TargetCatalog, catalog.Binding.LocalCatalogId);
                Assert.IsType<Outcome<SelectedDirectNativeCatalog?>.Conflict>(await target.ReadDirectNativeCatalogAsync(selected, true, token));
                var progress = Assert.IsType<DirectNativeReplicaProgress>(MediaSuccess(await target.ReadDirectNativeReplicaProgressAsync(actor.Agreement, actor.Target, token)));
                Assert.True(progress.MetadataReady);
                Assert.Equal(approved.Manifest.Files.Length, progress.AvailableAudioFiles);
                var retained = MediaSuccess(await target.ReadDirectNativeReceivedAudioAsync(selected, stable, item.RelativePath, token));
                Assert.Equal(item.Sha256, Assert.IsType<DirectPeerReceivedAudio>(retained).Content.Digest);
                Assert.Null(MediaSuccess(await target.ReadDirectNativeReceivedAudioAsync(new(actor.Agreement, Guid.NewGuid()), stable, item.RelativePath, token)));
            }
            Assert.Equal(audio, await File.ReadAllBytesAsync(Path.Combine(actor.TargetRoot, "album", "track.flac"), token));
            Assert.Equal(audio, await File.ReadAllBytesAsync(Path.Combine(actor.SourceRoot, "album", "track.flac"), token));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task PrepareOwnedMediaBaselineAsync(MediaStoreFixture actor, LiteDbDesktopPlaylistStore source, LiteDbDesktopPlaylistStore target,
        MediaEndpoints endpoints, DirectPeerProposalTranscript proof, DirectPeerSignedProof sourceApproval, DirectPeerSignedProof targetApproval,
        CancellationToken token)
    {
        var capability = new string('A', 64);
        var native = Path.Combine(actor.SourceStage, "source.db");
        var worker = new OwnedMediaBaselineFixture(new NativeBaselineTransportFixture(capability));
        VerifyAccepted(await endpoints.SenderJournal.OpenAsync(proof, actor.Source, actor.Target, token));
        VerifyAccepted(await endpoints.ReceiverJournal.OpenAsync(proof, actor.Target, actor.Source, token));
        foreach (var journal in new[] { endpoints.SenderJournal, endpoints.ReceiverJournal })
        {
            VerifyAccepted(await journal.RecordAsync(actor.Agreement, actor.Source, sourceApproval, 1, token));
            Assert.True(VerifyAccepted(await journal.RecordAsync(actor.Agreement, actor.Target, targetApproval, 2, token)).IsActive);
        }
        MediaSuccess(await ((IWriteUnitOfWork<IDirectPeerIdentityRepository>)target).ExecuteAsync(repository =>
        {
            repository.Add(new(actor.Target, "native-media-fixture", 1));
            return new Outcome<bool>.Success(true);
        }, token));
        MediaSuccess(await ((IWriteUnitOfWork<IDirectPeerIdentityRepository>)source).ExecuteAsync(repository =>
        {
            repository.Add(new(actor.Source, "native-media-fixture", 1));
            return new Outcome<bool>.Success(true);
        }, token));
        MediaSuccess(await ((INativeLibraryBindingStore)source).SaveNativeLibraryBindingAsync(
            new(source.StoreId, actor.Library, Guid.NewGuid(), Path.Combine(actor.SourceStage, "source.yaml"), native, actor.SourceRoot, capability, null, 0), 0, token));
        var root = MediaSuccess(await target.ApproveReceivingRootAsync(actor.TargetRoot, token));
        var receiver = new DirectNativeBaselineWorkspace(target, new(target, worker), actor.TargetStage);
        MediaSuccess(await receiver.AdmitAsync(actor.Target,
            new(actor.Agreement, 3, actor.TargetCatalog, DirectPeerCatalogChoice.CreateSeparateCatalog, root.Id), Guid.NewGuid(), token));
        var pending = Assert.Single(MediaSuccess(await receiver.ReadPendingAsync(actor.Target, token)));
        var exporter = new DirectNativeBaselineSource(source, source, new(source, worker), actor.SourceStage);
        await WithPairAsync(endpoints.SenderCertificate, endpoints.ReceiverCertificate, Key(endpoints.ReceiverCertificate), Key(endpoints.SenderCertificate),
            async (server, client, wire) =>
            {
                var sending = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, actor.Source, actor.Target, wire);
                var receiving = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, actor.Target, actor.Source, wire);
                await Task.WhenAll(sending, receiving);
                var transfer = receiver.TransferAsync(await receiving, pending, wire, wire);
                var first = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                await Task.WhenAll(transfer, (await sending).ServeNativeBaselineAsync(first, exporter, wire, wire));
                return true;
            }, token);
    }

    private static T MediaSuccess<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    private sealed class MediaStoreFixture(DirectoryInfo directory, DirectPeerPublicIdentity source, DirectPeerPublicIdentity target)
    {
        internal DirectPeerPublicIdentity Source { get; } = source;
        internal DirectPeerPublicIdentity Target { get; } = target;
        internal Guid Library { get; } = Guid.NewGuid();
        internal Guid Agreement { get; } = Guid.NewGuid();
        internal Guid TargetCatalog { get; } = Guid.NewGuid();
        internal string SourceRoot { get; } = directory.CreateSubdirectory("source-music").FullName;
        internal string TargetRoot { get; } = directory.CreateSubdirectory("target-music").FullName;
        internal string SourceStage { get; } = directory.CreateSubdirectory("source-stage").FullName;
        internal string TargetStage { get; } = directory.CreateSubdirectory("target-stage").FullName;
        internal LiteDbDesktopPlaylistStore OpenSource() => LiteDbDesktopPlaylistStore.Open(Path.Combine(directory.FullName, "source-store.db"), allowCreate: true);
        internal LiteDbDesktopPlaylistStore OpenTarget() => LiteDbDesktopPlaylistStore.Open(Path.Combine(directory.FullName, "target-store.db"), allowCreate: true);
    }

    private sealed class OwnedMediaBaselineFixture(INativeLibraryWorker baselineWorker) : INativeLibraryWorker
    {
        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            var result = await baselineWorker.ExecuteAsync(request, token);
            if (request.Operation == NativeWorkerOperation.ProvisionReplicaBaseline && request.Baseline is { } baseline)
                await File.WriteAllBytesAsync(request.Locations.CatalogPath + ".intent.json",
                    JsonSerializer.SerializeToUtf8Bytes(baseline, NativeWorkerJson.Default.NativeApprovedReplicaBaseline), token);
            return result;
        }
    }

    private sealed class CutAfterFirstOwnedRange(IDirectNativeMediaReceiver receiver) : IDirectNativeMediaReceiver
    {
        public Task<bool> AllowsManifestAsync(DirectNativeMediaRequest request, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source,
            CancellationToken token) => receiver.AllowsManifestAsync(request, local, source, token);

        public Task<Outcome<NativeApprovedReplicaMedia>> AdmitManifestAsync(DirectNativeMediaRequest request, NativeApprovedReplicaMedia approval,
            DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token) => receiver.AdmitManifestAsync(request, approval, local, source, token);

        public Task<Outcome<DirectNativeMediaFileAdmission>> ReadFileAsync(DirectNativeMediaFileRequest request, DirectPeerPublicIdentity local,
            DirectPeerPublicIdentity source, CancellationToken token) => receiver.ReadFileAsync(request, local, source, token);

        public async Task<Outcome<NativeReplicaMediaCheckpoint>> SaveCheckpointAsync(DirectNativeMediaFileRequest request, NativeReplicaMediaCheckpoint expected,
            NativeReplicaMediaCheckpoint next, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token)
        {
            var result = await receiver.SaveCheckpointAsync(request, expected, next, local, source, token);
            return result is Outcome<NativeReplicaMediaCheckpoint>.Success ? new Outcome<NativeReplicaMediaCheckpoint>.Cancelled() : result;
        }

        public Task<Outcome<NativeReplicaMediaReadback>> CommitFileAsync(DirectNativeMediaFileRequest request, NativeReplicaMediaCheckpoint expected,
            DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, Func<string, NativeReplicaMediaReadback> observeOnOwnerLane, CancellationToken token) =>
            receiver.CommitFileAsync(request, expected, local, source, observeOnOwnerLane, token);
    }
}
