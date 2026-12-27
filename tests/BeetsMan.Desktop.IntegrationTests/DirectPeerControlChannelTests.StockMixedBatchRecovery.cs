using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.DirectMixedBatchDispositionAssertions;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    private const string StockMixedPlaylist = "Mixed test playlist";

    /// <summary>Recovers a mixed Direct batch against the selected stock beets owner after reopening both stores.</summary>
    /// <remarks>2026-12-12: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind bind the private earlier effect, terminal child and retry control.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StockMixedBatchPreservesPrivateEffectAndExactApprovalAfterRestart(bool temporary)
    {
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var token = limit.Token;
        var directory = Directory.CreateTempSubdirectory("beets-stock-mixed-batch-");
        try
        {
            var actor = new MediaStoreFixture(directory, new(Guid.NewGuid(), Key(sourceCertificate)), new(Guid.NewGuid(), Key(targetCertificate)));
            var both = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, both, both);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target, [.. Enumerable.Repeat((byte)1, 32)],
                [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(3));
            var termsDigest = DirectPeerAgreementProof.GetTermsDigest(transcript);
            var firstOperation = Guid.NewGuid();
            var secondOperation = Guid.NewGuid();
            var publish = Guid.NewGuid();
            var appOrigin = Guid.NewGuid();
            MixedStockCatalog catalog;
            LibraryBatchScope scope;
            RequestContext request;
            LibraryBatchReview review;
            NativeApplyIntent first;
            NativeApplyIntent second;
            NativeApplyIntent? competing = null;
            StockOwner original;
            StockOwner afterFailure;
            MixedStockBatchWorker live;
            Outcome<LibraryBatchCommitReceipt>.DependencyFailure initialFailure;
            LibraryBatchMode firstMode;
            (long Native, int Playlist) firstFeed;
            bool earlyDelivery;

            using (var source = actor.OpenSource())
            using (var receiver = actor.OpenTarget())
            {
                catalog = await ProvisionMixedStockCatalogAsync(actor, source, receiver, sourceCertificate, targetCertificate, transcript, termsDigest, token);
                original = await ReadMixedStockOwnerAsync(catalog, token);
                Assert.Equal(("First original", "Second original"), (original.FirstTitle, original.SecondTitle));
                var selected = new DirectPeerCatalogTarget(actor.Agreement, catalog.Binding.LocalCatalogId);
                scope = new(actor.Library, actor.Source.InstanceId) { IsDirectPeer = true, NativeDirectCatalog = selected };
                request = new RequestContext(Guid.NewGuid(), appOrigin) { DirectCatalog = selected };
                var bus = BuildMixedNativeDispatcher(source, catalog.Binding, appOrigin, NewMixedStockProcess());
                review = await StageMixedStockReviewAsync(bus, source.StoreId, request, catalog, firstOperation, secondOperation, token);
                first = Assert.IsType<LibraryBatchChange.NativeMetadata>(review.Entries[0].Change).Intent;
                second = Assert.IsType<LibraryBatchChange.NativeMetadata>(review.Entries[1].Change).Intent;

                live = new(NewMixedStockProcess(), firstOperation, secondOperation, async cancellation =>
                {
                    if (temporary) return new NativeWorkerReply(NativeWorkerStatus.Unavailable, "fixture-mixed-native-readback-unavailable");
                    competing = await ApplyIndependentMixedStockEditAsync(source, catalog, second, cancellation);
                    return null;
                });
                bus = BuildMixedNativeDispatcher(source, catalog.Binding, appOrigin, live);
                initialFailure = Assert.IsType<Outcome<LibraryBatchCommitReceipt>.DependencyFailure>(
                    await bus.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value)), new(request, publish), token));
                Assert.Equal(temporary ? "fixture-mixed-native-readback-unavailable" : "native-before-record-changed", initialFailure.Code);
                firstMode = MediaSuccess(await bus.QueryAsync(new GetLibraryBatchMode(), request, token));
                firstFeed = await ReadMixedNativeFeedAsync(source, actor, scope, token);
                earlyDelivery = await HasMixedStockDeliveryAsync(source, actor, token);
                afterFailure = await ReadMixedStockOwnerAsync(catalog, token);
            }

            var storePath = Path.Combine(directory.FullName, "source-store.db");
            var before = ReadMixedStockJournal(storePath, catalog.Location, publish, first.Key, second.Key);
            Assert.Equal(temporary ? "Prepared" : "Held", before.Batch["State"].AsString);
            Assert.Equal("Accepted", before.First["DeliveryState"].AsDocument["State"].AsString);
            Assert.Equal("Prepared", before.Second["DeliveryState"].AsDocument["State"].AsString);
            var heldBefore = ReadMixedHeld(storePath, scope, publish, firstOperation, secondOperation);
            var reopenSeal = ReadMixedStockJournal(storePath, catalog.Location, publish, first.Key, second.Key);
            var beforeReplay = await ReadMixedStockOwnerAsync(catalog, token);
            var firstProvedBeforeReplay = await ReadOwnedStockEffectAsync(catalog, first, token);
            var competingProved = competing is not null && await ReadOwnedStockEffectAsync(catalog, competing, token);
            var reopenedWorker = new MixedStockBatchWorker(NewMixedStockProcess(), firstOperation, secondOperation);
            Outcome<LibraryBatchCommitReceipt> replay;
            LibraryBatchMode replayMode;
            (long Native, int Playlist) replayFeed;
            using (var source = actor.OpenSource())
            using (var receiver = actor.OpenTarget())
            {
                // The original owner binding and the distinct destination both have to reopen.
                var selected = MediaSuccess(await source.ReadDirectNativeCatalogAsync(scope.NativeDirectCatalog!.Value, false, token));
                Assert.Equal(catalog.Binding, Assert.IsType<SelectedDirectNativeCatalog>(selected).Binding);
                Assert.Equal(catalog.Destination, Assert.IsType<SelectedDirectNativeCatalog>(MediaSuccess(
                    await receiver.ReadDirectNativeCatalogAsync(new(actor.Agreement, actor.TargetCatalog), false, token))).Binding);
                earlyDelivery |= await HasMixedStockDeliveryAsync(source, actor, token);
                var bus = BuildMixedNativeDispatcher(source, catalog.Binding, appOrigin, reopenedWorker);
                replay = await bus.SendAsync(new ResumeLibraryBatchCommit(), new(request, Guid.NewGuid()), token);
                if (temporary)
                    await VerifyStockMixedDeliveriesAsync(source, actor, scope, first, second, token);
                else
                {
                    Assert.Equal(initialFailure, replay);
                    Assert.Equal(initialFailure, await bus.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value)),
                        new(request, publish), token));
                    Assert.Equal(0, reopenedWorker.SecondReadbacks);
                    Assert.False(await HasMixedStockDeliveryAsync(source, actor, token));
                }
                replayMode = MediaSuccess(await bus.QueryAsync(new GetLibraryBatchMode(), request, token));
                replayFeed = await ReadMixedNativeFeedAsync(source, actor, scope, token);
            }

            var after = ReadMixedStockJournal(storePath, catalog.Location, publish, first.Key, second.Key);
            var heldAfter = ReadMixedHeld(storePath, scope, publish, firstOperation, secondOperation);
            var afterReplay = await ReadMixedStockOwnerAsync(catalog, token);
            var expectedSeal = new StockSeal(catalog.Binding.LocalCatalogId, review.Version.BatchId, review.Version.Revision,
                review.ReviewId!.Value, termsDigest, 3, publish, firstOperation, secondOperation,
                NativeApprovalDigest.Compute(first), NativeApprovalDigest.Compute(second), StockMixedPlaylist);
            var expectedHold = new HeldEffect(actor.Library, actor.Agreement, actor.Source.InstanceId, publish, secondOperation,
                second.StableEntityId, NativeApprovalDigest.Compute(second), "native-before-record-changed",
                second.ExpectedNativeRevision!.Value + 1, "Independent newer owner");
            Verify(new(initialFailure.Retryable, replay is Outcome<LibraryBatchCommitReceipt>.Success,
                replay is Outcome<LibraryBatchCommitReceipt>.DependencyFailure { Retryable: true }, firstMode.IsCommitting, replayMode.IsCommitting,
                live.FirstWrites + reopenedWorker.FirstWrites, live.SecondWrites + reopenedWorker.SecondWrites, reopenedWorker.SecondAttempts,
                firstFeed.Native, firstFeed.Playlist, replayFeed.Native, replayFeed.Playlist, afterReplay.SecondTitle, heldBefore, heldAfter),
                expectedHold, temporary);
            if (temporary)
                Assert.True(await ReadOwnedStockEffectAsync(catalog, second, token));
            else
            {
                Assert.NotNull(competing);
                Assert.True(await ReadOwnedStockEffectAsync(catalog, competing, token));
                var rejectedChild = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ReadOutcome, catalog.Location,
                    new(second, NativeApprovalDigest.Compute(second))), token);
                Assert.Equal(NativeWorkerStatus.Pending, rejectedChild.Status);
                Assert.Null(rejectedChild.Mutation);
            }
            VerifyStock(new(afterFailure, beforeReplay, afterReplay, before.Seal, reopenSeal.Seal, after.Seal,
                firstProvedBeforeReplay, await ReadOwnedStockEffectAsync(catalog, first, token), competingProved, earlyDelivery,
                before.Batch.Equals(after.Batch) && before.First.Equals(after.First) && before.Second.Equals(after.Second)),
                original, expectedSeal, temporary);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Stages both selected stock records and the app-owned playlist through ordinary CQRS.</summary>
    /// <remarks>2026-12-26: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind report a failed stock tag read and whether the deadline was canceled before staging the edit. The original outcome still governs the assertion.</remarks>
    private static async Task<LibraryBatchReview> StageMixedStockReviewAsync(IRequestDispatcher bus, Guid profile, RequestContext request,
        MixedStockCatalog catalog, Guid first, Guid second, CancellationToken token)
    {
        MediaSuccess(await bus.SendAsync(new SetLibraryBatchMode(true, 0), new(request, Guid.NewGuid()), token));
        foreach (var (item, title, operation) in new[] { (catalog.First, "First approved", first), (catalog.Second, "Second approved", second) })
        {
            var stockRead = await bus.QueryAsync(new GetTrackTags(item.StableEntityId), request, token);
            if (stockRead is not Outcome<TrackTagSnapshot>.Success)
            {
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"Stock tag read before staging {operation}: {stockRead}. Test deadline cancelled: {token.IsCancellationRequested}.");
            }

            var stock = MediaSuccess(stockRead);
            var receipt = MediaSuccess(await bus.SendAsync(new EditTrackTags(item.StableEntityId,
                ImmutableDictionary<string, string?>.Empty.Add("title", title), stock.CatalogRevision), new(request, operation), token));
            Assert.NotNull(receipt.LocalBatch);
        }
        var draft = MediaSuccess(await bus.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.QueueSnapshot(profile, 1,
            [catalog.First.StableEntityId, catalog.Second.StableEntityId])), new(request, Guid.NewGuid()), token));
        Assert.NotNull(MediaSuccess(await bus.SendAsync(new SavePlaylist(draft.DraftId, StockMixedPlaylist, draft.Revision, null),
            new(request, Guid.NewGuid()), token)).LocalBatch);
        var review = MediaSuccess(await bus.QueryAsync(new GetLibraryBatchReview(), request, token));
        Assert.Equal(new[] { first, second }, review.Entries.Take(2).Select(item => item.OperationId));
        Assert.Equal(3, review.Entries.Length);
        return review;
    }

    /// <summary>Creates two stock owners and transfers an approved baseline over authenticated Direct pairing.</summary>
    private static async Task<MixedStockCatalog> ProvisionMixedStockCatalogAsync(MediaStoreFixture actor, LiteDbDesktopPlaylistStore source,
        LiteDbDesktopPlaylistStore receiver, System.Security.Cryptography.X509Certificates.X509Certificate2 sourceCertificate,
        System.Security.Cryptography.X509Certificates.X509Certificate2 targetCertificate, DirectPeerProposalTranscript transcript,
        string digest, CancellationToken token)
    {
        var catalogId = Guid.NewGuid();
        var seed = new NativeReplicaOperationKey(actor.Library, actor.Agreement, actor.Source.InstanceId, Guid.NewGuid());
        var location = new NativeLibraryLocations(Path.Combine(actor.SourceStage, "owner.yaml"),
            NativeReplicaProvisioning.CatalogPath(actor.SourceStage, seed, catalogId), actor.SourceRoot);
        await File.WriteAllTextAsync(location.ConfigurationPath, JsonSerializer.Serialize(new
        {
            directory = actor.SourceRoot, library = location.CatalogPath, plugins = Array.Empty<string>()
        }), token);
        var first = SeedItem("First original", "first.m4a", "Fixture A", 31);
        var second = SeedItem("Second original", "second.m4a", "Fixture B", 32);
        var files = new List<string> { location.ConfigurationPath };
        foreach (var (fixture, relative) in new[] { ("tone-44100-mono.m4a", "first.m4a"), ("tone-44100-stereo.m4a", "second.m4a"),
                     ("tone-44100-stereo.m4a", "private.m4a") })
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), token);
            foreach (var root in new[] { actor.SourceRoot, actor.TargetRoot })
            {
                var path = Path.Combine(root, relative);
                await File.WriteAllBytesAsync(path, bytes, token);
                files.Add(path);
            }
        }
        var plan = new NativeReplicaProvisioningIntent(1, seed, catalogId, new string('B', 64), 0, actor.SourceStage, location, [first, second]);
        var worker = NewMixedStockProcess();
        var proof = await worker.ExecuteAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, location,
            Baseline: new(plan, NativeReplicaProvisioning.ComputeDigest(plan))), token);
        Assert.True(proof.Status == NativeWorkerStatus.Success, proof.Code);
        var records = Assert.IsType<NativeReplicaBaselineReadback>(proof.Baseline).Records;
        var inspected = await InspectMixedStockOwnerAsync(location, token);
        var bindings = (INativeLibraryBindingStore)source;
        var binding = MediaSuccess(await bindings.SaveNativeLibraryBindingAsync(new(source.StoreId, actor.Library, catalogId,
            location.ConfigurationPath, location.CatalogPath, location.MusicRoot, inspected.Capabilities.CapabilityDigest, null, 0), 0, token));
        var keys = records.Select(row => new NativeEntityKeyUpdate(new(actor.Library, row.Kind, row.StableEntityId, catalogId,
            row.NativeKey, 1, row.IdentityDigest), null)).ToImmutableArray();
        MediaSuccess(await bindings.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision, keys, token));
        await EnrollMixedStockDestinationAsync(actor, source, receiver, worker, sourceCertificate, targetCertificate, transcript, digest, token);
        var destination = Assert.IsType<SelectedDirectNativeCatalog>(MediaSuccess(await receiver.ReadDirectNativeCatalogAsync(
            new(actor.Agreement, actor.TargetCatalog), false, token))).Binding;
        files.Add(destination.ConfigPath);
        files.Add(destination.CatalogPath);
        return new(binding, destination, location, Assert.Single(keys, item => item.Mapping.StableEntityId == first.StableEntityId).Mapping,
            Assert.Single(keys, item => item.Mapping.StableEntityId == second.StableEntityId).Mapping, [.. files]);

        static NativeReplicaBaselineEntry SeedItem(string title, string path, string artist, long key) =>
            new(Guid.NewGuid(), null, new(NativeEntityKind.Item, key, title, artist, "", "", null, path, "Rock", 2024, 1, 1, 1, new string('C', 64), []));
    }

    /// <summary>Completes both signed agreement approvals and the native owner-to-owner metadata transfer.</summary>
    private static async Task EnrollMixedStockDestinationAsync(MediaStoreFixture actor, LiteDbDesktopPlaylistStore source,
        LiteDbDesktopPlaylistStore receiver, INativeLibraryWorker stock, System.Security.Cryptography.X509Certificates.X509Certificate2 sourceCertificate,
        System.Security.Cryptography.X509Certificates.X509Certificate2 receiverCertificate, DirectPeerProposalTranscript transcript, string digest,
        CancellationToken token)
    {
        var senderJournal = new DirectPeerAgreementJournal(source, TimeProvider.System);
        var receiverJournal = new DirectPeerAgreementJournal(receiver, TimeProvider.System);
        VerifyAccepted(await senderJournal.OpenAsync(transcript, actor.Source, actor.Target, token));
        VerifyAccepted(await receiverJournal.OpenAsync(transcript, actor.Target, actor.Source, token));
        var first = Sign(sourceCertificate, actor.Source.InstanceId, digest, DirectPeerProofKind.Approve);
        var second = Sign(receiverCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Approve);
        foreach (var journal in new[] { senderJournal, receiverJournal })
        {
            VerifyAccepted(await journal.RecordAsync(actor.Agreement, actor.Source, first, 1, token));
            Assert.True(VerifyAccepted(await journal.RecordAsync(actor.Agreement, actor.Target, second, 2, token)).IsActive);
        }
        foreach (var (store, identity) in new[] { (source, actor.Source), (receiver, actor.Target) })
            MediaSuccess(await ((IWriteUnitOfWork<IDirectPeerIdentityRepository>)store).ExecuteAsync(repository =>
            {
                repository.Add(new(identity, "mixed-stock-fixture", 1));
                return new Outcome<bool>.Success(true);
            }, token));
        var root = MediaSuccess(await receiver.ApproveReceivingRootAsync(actor.TargetRoot, token));
        var workspace = new DirectNativeBaselineWorkspace(receiver, new(receiver, stock), actor.TargetStage);
        MediaSuccess(await workspace.AdmitAsync(actor.Target,
            new(actor.Agreement, 3, actor.TargetCatalog, DirectPeerCatalogChoice.CreateSeparateCatalog, root.Id), Guid.NewGuid(), token));
        var pending = Assert.Single(MediaSuccess(await workspace.ReadPendingAsync(actor.Target, token)));
        var exporter = new DirectNativeBaselineSource(source, source, new(source, stock), actor.SourceStage);
        await WithPairAsync(sourceCertificate, receiverCertificate, Key(receiverCertificate), Key(sourceCertificate),
            async (server, client, wire) =>
            {
                var sending = DirectPeerPairingSession.OpenAsync(server, senderJournal, actor.Source, actor.Target, wire);
                var receiving = DirectPeerPairingSession.OpenAsync(client, receiverJournal, actor.Target, actor.Source, wire);
                await Task.WhenAll(sending, receiving);
                var transfer = workspace.TransferAsync(await receiving, pending, wire, wire);
                var frame = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                await Task.WhenAll(transfer, (await sending).ServeNativeBaselineAsync(frame, exporter, wire, wire));
                return true;
            }, token);
    }

    /// <summary>Advances the second stock item under its own operation, outside the approved batch and its publication outbox.</summary>
    private static async Task<NativeApplyIntent> ApplyIndependentMixedStockEditAsync(LiteDbDesktopPlaylistStore source, MixedStockCatalog catalog,
        NativeApplyIntent later, CancellationToken token)
    {
        var current = Assert.Single((await InspectMixedStockOwnerAsync(catalog.Location, token)).Items,
            row => row.NativeKey == catalog.Second.NativeKey);
        Assert.Equal("Second original", current.Title);
        const string title = "Independent newer owner";
        var competitor = later with
        {
            Key = later.Key with { OperationId = Guid.NewGuid(), OriginInstanceId = Guid.NewGuid() },
            Before = current,
            Accepted = current with { Title = title, Fields = [.. current.Fields.Select(field => field.Name == "title" ? field with { Value = title } : field)] }
        };
        var approval = new NativeApprovedOperation(competitor, NativeApprovalDigest.Compute(competitor));
        var external = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Apply, catalog.Location, approval), token);
        Assert.True(external.Status == NativeWorkerStatus.Success, external.Code);
        Assert.Equal(competitor.Key, external.Mutation!.OwningOperation);
        var repository = (INativeLibraryBindingStore)source;
        var currentKey = Assert.IsType<NativeEntityKey>(MediaSuccess(await repository.ReadNativeEntityKeyAsync(later.Key.LibraryId,
            catalog.Binding.LocalCatalogId, NativeEntityKind.Item, later.StableEntityId, token)));
        Assert.Equal(later.ExpectedNativeRevision, currentKey.LastObservedRevision);
        // Record the independently observed stock revision through the owning key repository.
        var observedKey = currentKey with { LastObservedRevision = currentKey.LastObservedRevision + 1 };
        Assert.Equal(observedKey, Assert.Single(MediaSuccess(await repository.SaveNativeEntityKeysAsync(catalog.Binding.ProfileId,
            catalog.Binding.Revision, [new(observedKey, currentKey.LastObservedRevision)], token))));
        return competitor;
    }

    private static NativeLibraryProcessClient NewMixedStockProcess() => new(NativeCatalogRemovalIntegrationTests.CreateStockWorkerStartInfo);

    private static async Task<NativeCatalogInspection> InspectMixedStockOwnerAsync(NativeLibraryLocations location, CancellationToken token)
    {
        var reply = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Inspect, location), token);
        Assert.True(reply.Status == NativeWorkerStatus.Success, reply.Code);
        return Assert.IsType<NativeCatalogInspection>(reply.Inspection);
    }

    private static async Task<StockOwner> ReadMixedStockOwnerAsync(MixedStockCatalog catalog, CancellationToken token)
    {
        var inspected = await InspectMixedStockOwnerAsync(catalog.Location, token);
        var first = Assert.Single(inspected.Items, row => row.NativeKey == catalog.First.NativeKey);
        var second = Assert.Single(inspected.Items, row => row.NativeKey == catalog.Second.NativeKey);
        Assert.Equal(catalog.First.NativeIdentityDigest, first.IdentityDigest);
        Assert.Equal(catalog.Second.NativeIdentityDigest, second.IdentityDigest);
        var digests = new List<string>();
        foreach (var path in catalog.ProtectedFiles)
            digests.Add(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, token))));
        return new(first.Title, second.Title, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', digests)))));
    }

    private static async Task<bool> ReadOwnedStockEffectAsync(MixedStockCatalog catalog, NativeApplyIntent change, CancellationToken token)
    {
        var digest = NativeApprovalDigest.Compute(change);
        var result = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ReadOutcome, catalog.Location,
            new(change, digest)), token);
        return result is { Status: NativeWorkerStatus.Success, Mutation: { Record: { } record } proof } &&
            proof.OwningApprovalDigest == digest && proof.OwningOperation == change.Key &&
            record.NativeKey == change.Before!.NativeKey && NativeMetadataReplicaValues.SameEditableValues(record, change.Accepted);
    }

    private static async Task<bool> HasMixedStockDeliveryAsync(LiteDbDesktopPlaylistStore source, MediaStoreFixture actor, CancellationToken token) =>
        MediaSuccess(await ((INativeEditOutbox)source).ReadNativeEditDeliveryAsync(actor.Library, actor.Agreement, actor.Source.InstanceId,
            actor.Target.InstanceId, 1, token)) is not null;

    private static async Task VerifyStockMixedDeliveriesAsync(LiteDbDesktopPlaylistStore source, MediaStoreFixture actor,
        LibraryBatchScope scope, NativeApplyIntent first, NativeApplyIntent second, CancellationToken token)
    {
        var outbox = (INativeEditOutbox)source;
        foreach (var (position, intent) in new[] { (1L, first), (2L, second) })
        {
            var delivered = Assert.IsType<NativeEditDelivery>(MediaSuccess(await outbox.ReadNativeEditDeliveryAsync(actor.Library, actor.Agreement,
                actor.Source.InstanceId, actor.Target.InstanceId, position, token)));
            Assert.Equal(intent.Key, delivered.Approval.Intent.Key);
            Assert.Equal(NativeApprovalDigest.Compute(intent), delivered.Approval.ApprovedIntentDigest);
            Assert.Equal(intent.Accepted!.Title, delivered.Readback.Record?.Title);
            Assert.Null(delivered.AcknowledgedNativeRevision);
        }
        var playlist = Assert.Single(MediaSuccess(await source.ReadDirectNativePlaylistDeliveryAsync(scope, actor.Target.InstanceId, 0, token)));
        Assert.Equal(StockMixedPlaylist, playlist.Playlist.Name);
        Assert.Equal(new[] { first.StableEntityId, second.StableEntityId }, playlist.Playlist.Entries.Select(entry => entry.TrackId));
    }

    /// <summary>Reopens and checks the actual durable pending review and both private outbox rows.</summary>
    private static MixedStockJournal ReadMixedStockJournal(string databasePath, NativeLibraryLocations location, Guid operation,
        NativeReplicaOperationKey first, NativeReplicaOperationKey second)
    {
        using var store = new LiteDatabase(new ConnectionString { Filename = databasePath, ReadOnly = true });
        var batch = Assert.Single(store.GetCollection<BsonDocument>("pending_operations").Find(Query.EQ("OperationId", operation)),
            row => row["CommandType"].AsString == "DirectNativePlaylistBatch");
        var payload = batch["Payload"].AsDocument;
        var entries = store.GetCollection<BsonDocument>("native_edit_outbox").FindAll().ToArray();
        var earlier = ReadChild(first);
        var later = ReadChild(second);
        var seal = new StockSeal(payload["LocalCatalogId"].AsGuid, payload["BatchId"].AsGuid, payload["BatchRevision"].AsInt64,
            payload["ReviewId"].AsGuid, payload["ScopeDigest"].AsString, payload["ApprovalRevision"].AsInt64, batch["OperationId"].AsGuid,
            earlier["_id"].AsDocument["OperationId"].AsGuid, later["_id"].AsDocument["OperationId"].AsGuid,
            earlier["Intent"].AsDocument["ApprovedIntentDigest"].AsString, later["Intent"].AsDocument["ApprovedIntentDigest"].AsString,
            Assert.Single(payload["Playlists"].AsArray).AsDocument["Name"].AsString);
        return new(seal, batch, earlier, later);

        BsonDocument ReadChild(NativeReplicaOperationKey child)
        {
            var entry = Assert.Single(entries, row => row["_id"].AsDocument["OperationId"].AsGuid == child.OperationId);
            var key = entry["_id"].AsDocument;
            var intent = entry["Intent"].AsDocument;
            Assert.Equal((child.LibraryId, child.OriginInstanceId), (key["LibraryId"].AsGuid, key["OriginInstanceId"].AsGuid));
            Assert.Equal((payload["BatchId"].AsGuid, payload["ReviewId"].AsGuid, operation),
                (entry["BatchId"].AsGuid, entry["ReviewId"].AsGuid, intent["ApprovalOperationId"].AsGuid));
            Assert.Equal((location.ConfigurationPath, location.CatalogPath, location.MusicRoot),
                (intent["ConfigPath"].AsString, intent["CatalogPath"].AsString, intent["MusicRoot"].AsString));
            return entry;
        }
    }

    private sealed record MixedStockCatalog(NativeLibraryBinding Binding, NativeLibraryBinding Destination, NativeLibraryLocations Location,
        NativeEntityKey First, NativeEntityKey Second, string[] ProtectedFiles);

    private sealed record MixedStockJournal(StockSeal Seal, BsonDocument Batch, BsonDocument First, BsonDocument Second);

    /// <summary>Observes actual worker calls and intercepts only the first second-child read in the original run.</summary>
    private sealed class MixedStockBatchWorker(INativeLibraryWorker stock, Guid first, Guid second,
        Func<CancellationToken, Task<NativeWorkerReply?>>? beforeSecond = null) : INativeLibraryWorker
    {
        internal int FirstWrites { get; private set; }
        internal int SecondWrites { get; private set; }
        internal int SecondReadbacks { get; private set; }
        internal int SecondAttempts { get; private set; }

        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            var operation = request.Approval?.Intent.Key.OperationId;
            if (operation == second && request.Operation == NativeWorkerOperation.ReadOutcome)
            {
                SecondReadbacks++;
                if (SecondReadbacks == 1 && beforeSecond is not null && await beforeSecond(token).ConfigureAwait(false) is { } unavailable)
                    return unavailable;
            }
            var reply = await stock.ExecuteAsync(request, token).ConfigureAwait(false);
            if (request.Operation == NativeWorkerOperation.Apply)
            {
                if (operation == first && reply.Status == NativeWorkerStatus.Success) FirstWrites++;
                if (operation == second)
                {
                    SecondAttempts++;
                    if (reply.Status == NativeWorkerStatus.Success) SecondWrites++;
                }
            }
            return reply;
        }
    }
}
