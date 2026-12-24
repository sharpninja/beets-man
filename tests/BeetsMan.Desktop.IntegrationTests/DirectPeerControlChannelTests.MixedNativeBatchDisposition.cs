using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.DirectMixedBatchDispositionAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Reopens a mixed Direct review after a missing result or a competing later native child.</summary>
    /// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves the private first child and the later conflicting owner.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedDirectBatchKeepsEarlierEffectPrivateAndHoldsTerminalConflictAfterRestart(bool temporary)
    {
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("beets-mixed-direct-disposition-");
        try
        {
            var actor = new MediaStoreFixture(directory, new(Guid.NewGuid(), Key(sourceCertificate)), new(Guid.NewGuid(), Key(targetCertificate)));
            var both = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, both, both);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target, [.. Enumerable.Repeat((byte)1, 32)],
                [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(2));
            var digest = DirectPeerAgreementProof.GetTermsDigest(transcript);
            var firstId = Guid.NewGuid();
            var secondId = Guid.NewGuid();
            var publishId = Guid.NewGuid();
            var appOrigin = Guid.NewGuid();
            LibraryBatchScope scope;
            NativeLibraryBinding binding;
            NativeApplyIntent secondIntent;
            MixedNativeOwner worker;
            LibraryBatchReview review;
            Outcome<LibraryBatchCommitReceipt>.DependencyFailure firstResult;
            LibraryBatchMode firstMode;
            (long Native, int Playlist) firstFeed;
            long expectedObservedRevision = 0;

            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var endpoints = new MediaEndpoints(sourceCertificate, targetCertificate, new(source, TimeProvider.System), new(target, TimeProvider.System),
                    actor.Source, actor.Target);
                await PrepareOwnedMediaBaselineAsync(actor, source, target, endpoints, transcript,
                    Sign(sourceCertificate, actor.Source.InstanceId, digest, DirectPeerProofKind.Approve),
                    Sign(targetCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Approve), token);

                var owner = (INativeLibraryBindingStore)source;
                binding = Assert.IsType<NativeLibraryBinding>(MediaSuccess(await owner.ReadNativeLibraryBindingAsync(source.StoreId, token)));
                var location = new NativeLibraryLocations(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot);
                var inspected = await new NativeBaselineTransportFixture(new string('A', 64)).ExecuteAsync(new(NativeWorkerOperation.Inspect, location), token);
                var initial = Assert.Single(inspected.Inspection!.Items, item => item.RelativeAudioPath == "single.flac");
                var targetKey = Assert.Single(MediaSuccess(await owner.ReadNativeEntityKeysAsync(actor.Library, binding.LocalCatalogId, token)),
                    key => key.EntityKind == NativeEntityKind.Item && key.NativeKey == initial.NativeKey);
                var selection = new DirectPeerCatalogTarget(actor.Agreement, binding.LocalCatalogId);
                scope = new(actor.Library, actor.Source.InstanceId) { IsDirectPeer = true, NativeDirectCatalog = selection };
                var afterFirst = initial with { Title = "First approved" };
                var firstIntent = new NativeApplyIntent(1, new(actor.Library, actor.Agreement, actor.Source.InstanceId, firstId),
                    binding.LocalCatalogId, NativeEntityKind.Item, targetKey.StableEntityId, initial, afterFirst, null, targetKey.LastObservedRevision);
                secondIntent = firstIntent with { Key = firstIntent.Key with { OperationId = secondId }, Before = afterFirst,
                    Accepted = afterFirst with { Title = "Second approved" }, ExpectedNativeRevision = targetKey.LastObservedRevision + 1 };
                expectedObservedRevision = targetKey.LastObservedRevision + 2;
                worker = new(initial, firstId, secondId, temporary, async current =>
                {
                    var live = Assert.IsType<NativeEntityKey>(MediaSuccess(await owner.ReadNativeEntityKeyAsync(actor.Library, binding.LocalCatalogId,
                        NativeEntityKind.Item, targetKey.StableEntityId, token)));
                    Assert.Equal(secondIntent.ExpectedNativeRevision, live.LastObservedRevision);
                    var next = live with { LastObservedRevision = expectedObservedRevision };
                    Assert.Equal(next, Assert.Single(MediaSuccess(await owner.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision,
                        [new(next, live.LastObservedRevision)], token))));
                    current.ReplaceWithCompeting(current.Current with { Title = "Independent newer owner" });
                });

                var dispatcher = BuildMixedNativeDispatcher(source, binding, appOrigin, worker);
                var request = new RequestContext(Guid.NewGuid(), appOrigin) { DirectCatalog = selection };
                var ownerRequest = request with { OriginInstanceId = scope.OriginInstanceId };
                CommandContext Command() => new(request, Guid.NewGuid());
                MediaSuccess(await dispatcher.SendAsync(new SetLibraryBatchMode(true, 0), Command(), token));
                var stage = new LibraryBatchHandlers(scope, source, new NativeEditChannelLegacyDenied());
                MediaSuccess(await stage.StageAsync(new LibraryBatchChange.NativeMetadata(firstIntent), new(ownerRequest, firstId), token));
                MediaSuccess(await stage.StageAsync(new LibraryBatchChange.NativeMetadata(secondIntent), new(ownerRequest, secondId), token));
                var draft = MediaSuccess(await dispatcher.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.QueueSnapshot(source.StoreId, 1,
                    [targetKey.StableEntityId])), Command(), token));
                Assert.NotNull(MediaSuccess(await dispatcher.SendAsync(new SavePlaylist(draft.DraftId, "Mixed test playlist", draft.Revision, null),
                    Command(), token)).LocalBatch);
                review = MediaSuccess(await dispatcher.QueryAsync(new GetLibraryBatchReview(), request, token));
                Assert.Equal(new[] { firstId, secondId }, review.Entries.Take(2).Select(entry => entry.OperationId));
                Assert.Equal(3, review.Entries.Length);

                firstResult = Assert.IsType<Outcome<LibraryBatchCommitReceipt>.DependencyFailure>(await dispatcher.SendAsync(
                    new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value)), new(request, publishId), token));
                Assert.Equal(temporary ? "fixture-mixed-native-readback-unavailable" : "native-before-record-changed", firstResult.Code);
                firstMode = MediaSuccess(await dispatcher.QueryAsync(new GetLibraryBatchMode(), request, token));
                firstFeed = await ReadMixedNativeFeedAsync(source, actor, scope, token);
                Assert.Equal(1, worker.FirstWrites);
                Assert.Equal(0, worker.SecondWrites);
            }

            var databasePath = Path.Combine(directory.FullName, "source-store.db");
            var before = ReadMixedHeld(databasePath, scope, publishId, firstId, secondId);
            worker.Reopen();
            bool replaySucceeded;
            bool replayRetryable;
            LibraryBatchMode replayMode;
            (long Native, int Playlist) replayFeed;
            using (var reopened = actor.OpenSource())
            {
                var dispatcher = BuildMixedNativeDispatcher(reopened, binding, appOrigin, worker);
                var request = new RequestContext(Guid.NewGuid(), appOrigin) { DirectCatalog = scope.NativeDirectCatalog };
                var replay = await dispatcher.SendAsync(new ResumeLibraryBatchCommit(), new(request, Guid.NewGuid()), token);
                replaySucceeded = replay is Outcome<LibraryBatchCommitReceipt>.Success;
                replayRetryable = replay is Outcome<LibraryBatchCommitReceipt>.DependencyFailure { Retryable: true };
                if (!temporary)
                {
                    Assert.Equal(firstResult, replay);
                    Assert.Equal(firstResult, await dispatcher.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value)),
                        new(request, publishId), token));
                    Assert.Equal(0, worker.SecondReadbacksSinceRestart);
                }
                replayMode = MediaSuccess(await dispatcher.QueryAsync(new GetLibraryBatchMode(), request, token));
                replayFeed = await ReadMixedNativeFeedAsync(reopened, actor, scope, token);
            }

            var after = ReadMixedHeld(databasePath, scope, publishId, firstId, secondId);
            Verify(new(firstResult.Retryable, replaySucceeded, replayRetryable, firstMode.IsCommitting, replayMode.IsCommitting,
                    worker.FirstWrites, worker.SecondWrites, worker.SecondAttemptsSinceRestart, firstFeed.Native, firstFeed.Playlist,
                    replayFeed.Native, replayFeed.Playlist, worker.CurrentTitle, before, after),
                new(actor.Library, actor.Agreement, actor.Source.InstanceId, publishId, secondId, secondIntent.StableEntityId,
                    NativeApprovalDigest.Compute(secondIntent), "native-before-record-changed", expectedObservedRevision, "Independent newer owner"), temporary);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static DirectPeerCatalogDispatcher BuildMixedNativeDispatcher(LiteDbDesktopPlaylistStore store,
        NativeLibraryBinding binding, Guid origin, INativeLibraryWorker worker) =>
        new(new RequestDispatcher.Builder().Build(), store, origin, binding.MusicRoot, new(store, worker));

    private static async Task<(long Native, int Playlist)> ReadMixedNativeFeedAsync(LiteDbDesktopPlaylistStore source, MediaStoreFixture actor,
        LibraryBatchScope scope, CancellationToken token) => (MediaSuccess(await ((INativeEditOutbox)source).ReadNativeEditDeliveryPositionAsync(
            actor.Library, actor.Agreement, actor.Source.InstanceId, token)),
        MediaSuccess(await source.ReadDirectNativePlaylistDeliveryAsync(scope, actor.Target.InstanceId, 0, token)).Length);

    private static HeldEffect? ReadMixedHeld(string databasePath, LibraryBatchScope scope, Guid batch, Guid firstChild, Guid secondChild)
    {
        using var db = new LiteDatabase(databasePath);
        var pending = db.GetCollection<BsonDocument>("pending_operations");
        var batchRow = Assert.Single(pending.Find(Query.EQ("OperationId", batch)), row => row["CommandType"].AsString == "DirectNativePlaylistBatch");
        var outbox = db.GetCollection<BsonDocument>("native_edit_outbox");
        var earlier = Assert.Single(outbox.FindAll(), row => row["_id"].AsDocument["OperationId"].AsGuid == firstChild);
        Assert.True(earlier["DeliveryState"].AsDocument["AcceptedNativeRevision"].AsInt64 > 0);
        if (batchRow["State"].AsString != "Held") return null;
        var later = Assert.Single(outbox.FindAll(), row => row["_id"].AsDocument["OperationId"].AsGuid == secondChild);
        Assert.True(later["DeliveryState"].AsDocument["AcceptedNativeRevision"].IsNull);
        var hold = batchRow["NativeHold"].AsDocument;
        Assert.Equal(scope.NativeDirectCatalog!.Value.LocalCatalogId, batchRow["Payload"].AsDocument["LocalCatalogId"].AsGuid);
        return new(batchRow["LibraryId"].AsGuid, batchRow["DirectAgreementId"].AsGuid, batchRow["OriginInstanceId"].AsGuid,
            batchRow["OperationId"].AsGuid, hold["NativeOperationId"].AsGuid, hold["StableEntityId"].AsGuid,
            hold["ApprovedIntentDigest"].AsString, hold["Code"].AsString, hold["ObservedRevision"].AsInt64,
            hold["ObservedNative"].AsDocument["Record"].AsDocument["Title"].AsString);
    }

    private sealed class MixedNativeOwner(NativeEntityRecord initial, Guid firstId, Guid secondId, bool temporary,
        Func<NativeEditChannelOwner, Task> advanceOwner) : INativeLibraryWorker
    {
        private readonly NativeEditChannelOwner owner = new(initial);
        private bool reopened;
        private bool observedSecond;
        internal int FirstWrites { get; private set; }
        internal int SecondWrites { get; private set; }
        internal int SecondAttemptsSinceRestart { get; private set; }
        internal int SecondReadbacksSinceRestart { get; private set; }
        internal string CurrentTitle => owner.Current.Title;

        internal void Reopen() => reopened = true;

        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            var id = request.Approval?.Intent.Key.OperationId;
            if (id == secondId && request.Operation == NativeWorkerOperation.ReadOutcome && !observedSecond)
            {
                observedSecond = true;
                if (temporary) return new(NativeWorkerStatus.Unavailable, "fixture-mixed-native-readback-unavailable");
                await advanceOwner(owner).ConfigureAwait(false);
            }
            var reply = await owner.ExecuteAsync(request, token).ConfigureAwait(false);
            if (id == secondId && reopened && request.Operation == NativeWorkerOperation.ReadOutcome) SecondReadbacksSinceRestart++;
            if (request.Operation != NativeWorkerOperation.Apply) return reply;
            if (id == secondId && reopened) SecondAttemptsSinceRestart++;
            if (reply.Status == NativeWorkerStatus.Success)
            {
                if (id == firstId) FirstWrites++;
                if (id == secondId) SecondWrites++;
            }
            return reply;
        }
    }
}
