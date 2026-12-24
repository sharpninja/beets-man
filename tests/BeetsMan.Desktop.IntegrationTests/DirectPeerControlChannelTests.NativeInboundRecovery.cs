using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Reopens a prepared native recipient from ordinary desktop startup before peer discovery has started.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind require the persisted original and owner-attributed outcome.</remarks>
    [Theory]
    [InlineData("prepared")]
    [InlineData("owned-marker")]
    [InlineData("legacy-hash-only")]
    [InlineData("competing-same-values")]
    public async Task PreparedDirectNativeEditResumesFromStartupWithoutSender(string interrupted)
    {
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("beets-direct-native-inbound-local-");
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
            var storage = JsonBootstrapFile.ResolveDefaults(directory.FullName, actor.TargetRoot) with
            {
                DatabasePath = Path.Combine(directory.FullName, "target-store.db")
            };
            await File.WriteAllBytesAsync(Path.Combine(actor.SourceRoot, "single.flac"), [2, 4, 6], token);
            var operation = new NativeReplicaOperationKey(actor.Library, actor.Agreement, actor.Source.InstanceId, Guid.NewGuid());
            var tags = "Recovered without sender";
            DirectNativeEditFrame frame;
            NativeEditChannelOwner targetWorker;
            NativeEntityKey targetKey;
            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var endpoints = new MediaEndpoints(sourceCertificate, targetCertificate, new(source, TimeProvider.System), new(target, TimeProvider.System),
                    actor.Source, actor.Target);
                await PrepareOwnedMediaBaselineAsync(actor, source, target, endpoints, transcript, sourceApproval, targetApproval, token);
                var sourceBindings = (INativeLibraryBindingStore)source;
                var targetBindings = (INativeLibraryBindingStore)target;
                var sourceOwner = Assert.IsType<NativeLibraryBinding>(MediaSuccess(await sourceBindings.ReadNativeLibraryBindingAsync(source.StoreId, token)));
                var locations = new NativeLibraryLocations(sourceOwner.ConfigPath, sourceOwner.CatalogPath, sourceOwner.MusicRoot);
                var inspected = await new NativeBaselineTransportFixture(new string('A', 64)).ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token);
                var before = Assert.Single(inspected.Inspection!.Items, item => item.RelativeAudioPath == "single.flac");
                var sourceKey = Assert.Single(MediaSuccess(await sourceBindings.ReadNativeEntityKeysAsync(actor.Library, sourceOwner.LocalCatalogId,
                    token)), key => key.EntityKind == NativeEntityKind.Item && key.NativeKey == before.NativeKey);
                targetKey = Assert.IsType<NativeEntityKey>(MediaSuccess(await targetBindings.ReadNativeEntityKeyAsync(actor.Library,
                    actor.TargetCatalog, NativeEntityKind.Item, sourceKey.StableEntityId, token)));
                var sourceWorker = new NativeEditChannelOwner(before);
                targetWorker = new(before with { NativeKey = targetKey.NativeKey, IdentityDigest = targetKey.NativeIdentityDigest }) { DeferApply = true };
                var receiver = new DirectNativeMetadataReconciler(target, targetWorker);
                var from = Assert.Single(MediaSuccess(await receiver.ReadPendingScopesAsync(actor.Target, token)));
                await CommitNativeChannelAuthorEdit(source, actor.Source, sourceWorker, new(1, operation, sourceOwner.LocalCatalogId,
                    NativeEntityKind.Item, sourceKey.StableEntityId, before, before with { Title = tags }, null, sourceKey.LastObservedRevision), token);
                var sender = new DirectNativeMetadataReconciler(source, sourceWorker);
                frame = Assert.IsType<DirectNativeEditFrame>(MediaSuccess(await sender.ReadOutboundAsync(new(from.Inbound, 1), actor.Source, actor.Target, token)));
                Assert.IsType<Outcome<DirectNativeEditAck>.DependencyFailure>(await receiver.ApplyInboundAsync(frame, actor.Target, actor.Source, token));
                var prepared = Assert.IsType<NativeApplyRecord>(MediaSuccess(await target.ReadNativeApplyAsync(operation, token)));
                Assert.Equal(NativeApplyState.Prepared, prepared.State);
                Assert.Equal(0, targetWorker.Writes);
                targetWorker.DeferApply = false;
                if (interrupted == "owned-marker")
                {
                    var admitted = MediaSuccess(await target.ReadDirectNativeEditAdmissionAsync(frame, actor.Target, actor.Source, token));
                    var owner = new NativeLibraryLocations(admitted.Binding.ConfigPath, admitted.Binding.CatalogPath, admitted.Binding.MusicRoot);
                    Assert.Equal(NativeWorkerStatus.Success, (await targetWorker.ExecuteAsync(
                        new(NativeWorkerOperation.Apply, owner, prepared.Approval), token)).Status);
                    Assert.Equal(1, targetWorker.Writes);
                    Assert.Equal(0L, MediaSuccess(await receiver.ReadInboundPositionAsync(from.Inbound, actor.Target, actor.Source, token)));
                }
                if (interrupted == "competing-same-values")
                    targetWorker.ReplaceWithCompeting(targetWorker.Current with { Title = tags });
            }

            if (interrupted == "legacy-hash-only")
            {
                using var persisted = new LiteDatabase(storage.DatabasePath);
                var receipts = persisted.GetCollection<BsonDocument>("pending_operations");
                var saved = Assert.Single(receipts.Find(Query.EQ("CommandType", "DirectNativeMetadataEdit")));
                Assert.True(saved.ContainsKey(NativeInboundRecoveryEnvelope.Column));
                saved.Remove(NativeInboundRecoveryEnvelope.Column);
                Assert.True(receipts.Update(saved));
            }
            var settings = new JsonBootstrapFile(storage);
            var probe = await settings.ReadAsync(token);
            MediaSuccess(await settings.WriteAsync(storage, probe.Stamp, token));
            await using (var app = new DesktopStartup(storage, [], actor.Library, actor.Target.InstanceId,
                _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(), nativeWorker: targetWorker))
            {
                var started = MediaSuccess(await app.StartAsync(token));
                Assert.NotNull(started.Workspace);
                var discovery = MediaSuccess(await started.Workspace.QueryAsync(new GetDirectPeerState(), new(Guid.NewGuid(), actor.Target.InstanceId), token)).Discovery;
                Assert.False(discovery.Enabled);
                Assert.Empty(discovery.Candidates);
            }

            using var reopened = actor.OpenTarget();
            var recovered = new DirectNativeMetadataReconciler(reopened, targetWorker);
            var progress = MediaSuccess(await recovered.ReadInboundProgressAsync(frame.Scope, actor.Target, actor.Source, token));
            if (interrupted == "competing-same-values")
            {
                Assert.Equal((0, tags), (targetWorker.Writes, targetWorker.Current.Title));
                Assert.Equal(0L, progress.ThroughPosition);
                Assert.Null(progress.LatestAcknowledgment);
                var competing = Assert.IsType<NativeApplyRecord>(MediaSuccess(await reopened.ReadNativeApplyAsync(operation, token)));
                Assert.Equal(NativeApplyState.Conflict, competing.State);
                Assert.Null(competing.Verification);
                Assert.Equal(tags, competing.Conflict!.ObservedNative!.Record!.Title);
                return;
            }
            if (interrupted == "legacy-hash-only")
            {
                Assert.Equal(0L, progress.ThroughPosition);
                Assert.Equal(0, targetWorker.Writes);
                Assert.Null(progress.LatestAcknowledgment);
                MediaSuccess(await recovered.ApplyInboundAsync(frame, actor.Target, actor.Source, token));
                progress = MediaSuccess(await recovered.ReadInboundProgressAsync(frame.Scope, actor.Target, actor.Source, token));
            }
            Assert.Equal((1, tags), (targetWorker.Writes, targetWorker.Current.Title));
            Assert.Equal(1L, progress.ThroughPosition);
            Assert.Equal(frame.Delivery.Approval.ApprovedIntentDigest, progress.LatestAcknowledgment!.Acknowledgment.ApprovalDigest);
            var retained = Assert.IsType<NativeApplyRecord>(MediaSuccess(await reopened.ReadNativeApplyAsync(operation, token)));
            Assert.Equal(NativeApplyState.Applied, retained.State);
            Assert.Equal(operation, retained.Verification!.Mutation.OwningOperation);
            Assert.Equal(targetKey.LastObservedRevision + 1, MediaSuccess(await ((INativeLibraryBindingStore)reopened)
                .ReadNativeEntityKeyAsync(actor.Library, actor.TargetCatalog, NativeEntityKind.Item, targetKey.StableEntityId, token))!.LastObservedRevision);
        }
        finally { directory.Delete(recursive: true); }
    }
}
