using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Durably applies one native edit over pinned mutual TLS and replays the original receipt after the first acknowledgment is lost.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind exercise the typed poll, exact outbox acknowledgment and real receiver journal.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NativeEditChannelRecoversDroppedAcknowledgmentFromTheNextAuthenticatedPoll(bool remove, bool independentlyAbsent)
    {
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("beets-native-edit-tls-reconnect-");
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
            DirectNativeEditScope scope;
            NativeEditChannelOwner targetWorker;
            Guid editId;
            Guid stableItem;
            var sourceAudioPath = Path.Combine(actor.SourceRoot, "single.flac");
            var targetAudioPath = Path.Combine(actor.TargetRoot, "single.flac");
            byte[] sourceAudio;
            byte[] targetAudio;
            await File.WriteAllBytesAsync(sourceAudioPath, [1, 2, 3, 4], token);
            await File.WriteAllBytesAsync(targetAudioPath, [1, 2, 3, 4], token);
            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var endpoints = new MediaEndpoints(sourceCertificate, targetCertificate, new(source, TimeProvider.System), new(target, TimeProvider.System),
                    actor.Source, actor.Target);
                await PrepareOwnedMediaBaselineAsync(actor, source, target, endpoints, transcript, sourceApproval, targetApproval, token);
                var sourceBinding = Assert.IsType<NativeLibraryBinding>(MediaSuccess(await ((INativeLibraryBindingStore)source).ReadNativeLibraryBindingAsync(source.StoreId, token)));
                var sourceLocations = new NativeLibraryLocations(sourceBinding.ConfigPath, sourceBinding.CatalogPath, sourceBinding.MusicRoot);
                var stock = await new NativeBaselineTransportFixture(new string('A', 64)).ExecuteAsync(new(NativeWorkerOperation.Inspect, sourceLocations), token);
                var sourceBefore = Assert.Single(stock.Inspection!.Items, item => item.RelativeAudioPath == "single.flac");
                var sourceOwner = Assert.Single(MediaSuccess(await ((INativeLibraryBindingStore)source).ReadNativeEntityKeysAsync(actor.Library,
                    sourceBinding.LocalCatalogId, token)), mapping => mapping.EntityKind == NativeEntityKind.Item && mapping.NativeKey == sourceBefore.NativeKey);
                var targetOwner = Assert.IsType<NativeEntityKey>(MediaSuccess(await ((INativeLibraryBindingStore)target).ReadNativeEntityKeyAsync(actor.Library,
                    actor.TargetCatalog, NativeEntityKind.Item, sourceOwner.StableEntityId, token)));
                stableItem = sourceOwner.StableEntityId;
                sourceAudio = await File.ReadAllBytesAsync(sourceAudioPath, token);
                targetAudio = await File.ReadAllBytesAsync(targetAudioPath, token);
                var sourceWorker = new NativeEditChannelOwner(sourceBefore);
                targetWorker = new(sourceBefore with { NativeKey = targetOwner.NativeKey, IdentityDigest = targetOwner.NativeIdentityDigest });
                var receiver = new DirectNativeMetadataReconciler(target, targetWorker);
                var sender = new DirectNativeMetadataReconciler(source, sourceWorker);
                var pending = Assert.Single(MediaSuccess(await receiver.ReadPendingScopesAsync(actor.Target, token)));
                scope = pending.Inbound;
                PlaylistSavedReceipt? playlist = null;
                var sourceScope = new DirectNativeSourceBinding(sourceBinding, scope.AgreementRevision, digest);
                if (remove)
                {
                    playlist = await SaveRetainedDirectConflictPlaylistAsync(source, actor.Library, actor.Source.InstanceId,
                        new(actor.Agreement, sourceBinding.LocalCatalogId), stableItem, token);
                    var unattributed = new NativeEditChannelOwner(sourceBefore);
                    unattributed.ObserveUnattributedRemoval();
                    var unprovedRows = MediaSuccess(await new NativeWorkspaceCatalog(source, unattributed).ReadAsync(sourceBinding, token));
                    var unproved = MediaSuccess(await source.ReadDirectNativeSourceListenersAsync(sourceScope, unprovedRows, token));
                    Assert.Null(unproved.Retired);
                    Assert.DoesNotContain(unproved.Records, record => record.Change.RecordId == playlist!.PlaylistId);
                }
                editId = Guid.NewGuid();
                var edit = new NativeApplyIntent(1, new(actor.Library, actor.Agreement, actor.Source.InstanceId, editId), sourceBinding.LocalCatalogId,
                    NativeEntityKind.Item, sourceOwner.StableEntityId, sourceBefore, remove ? null : sourceBefore with { Title = "Acknowledgment recovered" }, null,
                    sourceOwner.LastObservedRevision);
                await CommitNativeChannelAuthorEdit(source, actor.Source, sourceWorker, edit, token);
                Assert.Equal(!remove, sourceWorker.IsPresent);
                if (remove)
                {
                    var frame = Assert.IsType<DirectNativeEditFrame>(MediaSuccess(await sender.ReadOutboundAsync(new(scope, 1), actor.Source, actor.Target, token)));
                    var deletedRows = MediaSuccess(await new NativeWorkspaceCatalog(source, sourceWorker).ReadAsync(sourceBinding, token));
                    var retained = MediaSuccess(await source.ReadDirectNativeSourceListenersAsync(sourceScope, deletedRows, token));
                    Assert.False(deletedRows.Tracks.ContainsKey(stableItem));
                    Assert.Equal(new[] { stableItem }, retained.Retired);
                    var captured = Assert.IsType<ReplicaPlaylist>(Assert.Single(retained.Records,
                        record => record.Change.RecordId == playlist!.PlaylistId).Change.Entity);
                    Assert.Equal(stableItem, Assert.Single(captured.Entries).TrackId);
                    Assert.True(frame.Delivery.Readback.WasRemoved);
                    Assert.Null(frame.Delivery.Readback.Record);
                    Assert.Null(frame.Delivery.Approval.Intent.FileEffect);
                    var forged = frame with { Delivery = frame.Delivery with
                        { Readback = frame.Delivery.Readback with { OwningApprovalDigest = new string('E', 64) } } };
                    Assert.IsType<Outcome<DirectNativeEditAck>.Invalid>(await receiver.ApplyInboundAsync(forged, actor.Target, actor.Source, token));
                    var fileIntent = frame.Delivery.Approval.Intent with
                    {
                        FileEffect = new(Guid.NewGuid(), "single.flac", new string('C', 64), new string('D', 64), 1)
                    };
                    var fileDigest = NativeApprovalDigest.Compute(fileIntent);
                    var withFile = frame with { Delivery = frame.Delivery with { Approval = new(fileIntent, fileDigest),
                        Readback = frame.Delivery.Readback with { OwningApprovalDigest = fileDigest } } };
                    Assert.IsType<Outcome<DirectNativeEditAck>.Invalid>(await receiver.ApplyInboundAsync(withFile, actor.Target, actor.Source, token));
                    if (independentlyAbsent)
                    {
                        targetWorker.ObserveUnattributedRemoval();
                        var held = Assert.IsType<Outcome<DirectNativeEditAck>.Conflict>(
                            await receiver.ApplyInboundAsync(frame, actor.Target, actor.Source, token));
                        Assert.Equal("direct-native-edit-conflict-held", held.Code);
                        Assert.Equal(0L, MediaSuccess(await receiver.ReadInboundPositionAsync(scope, actor.Target, actor.Source, token)));
                        Assert.Equal(0, targetWorker.Writes);
                        var unchanged = MediaSuccess(await ((INativeLibraryBindingStore)target).ReadNativeEntityKeyAsync(actor.Library,
                            actor.TargetCatalog, NativeEntityKind.Item, stableItem, token));
                        Assert.Equal(targetOwner, unchanged);
                        Assert.Equal(sourceAudio, await File.ReadAllBytesAsync(sourceAudioPath, token));
                        Assert.Equal(targetAudio, await File.ReadAllBytesAsync(targetAudioPath, token));
                        return;
                    }
                }

                await WithPairAsync(sourceCertificate, targetCertificate, Key(targetCertificate), Key(sourceCertificate), async (server, client, wire) =>
                {
                    using var receiverWire = CancellationTokenSource.CreateLinkedTokenSource(wire);
                    targetWorker.FirstWrite = receiverWire.Cancel;
                    var offering = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, actor.Source, actor.Target, wire);
                    var polling = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, actor.Target, actor.Source, wire);
                    await Task.WhenAll(offering, polling);
                    var pull = (await polling).PullNativeEditAsync(scope, 0, null, receiver, receiverWire.Token, token);
                    var request = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                    Assert.Equal(DirectPeerControlKind.NativeEditPoll, request.Kind);
                    var serve = (await offering).ServeNativeEditAsync(request, sender, wire);
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pull);
                    await Assert.ThrowsAnyAsync<IOException>(() => serve);
                    return true;
                }, token);
                targetWorker.FirstWrite = null;
                Assert.Equal(1, targetWorker.Writes);
                var unsent = Assert.IsType<NativeEditDelivery>(MediaSuccess(await ((INativeEditOutbox)source).ReadNativeEditDeliveryAsync(actor.Library,
                    actor.Agreement, actor.Source.InstanceId, actor.Target.InstanceId, 1, token)));
                Assert.Null(unsent.AcknowledgedNativeRevision);
            }

            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var sender = new DirectNativeMetadataReconciler(source, new NativeEditChannelOwner(targetWorker.Current));
                var receiver = new DirectNativeMetadataReconciler(target, targetWorker);
                var progress = MediaSuccess(await receiver.ReadInboundProgressAsync(scope, actor.Target, actor.Source, token));
                var exact = Assert.IsType<DirectNativeEditAck>(progress.LatestAcknowledgment);
                Assert.Equal((0L, 1L, editId, 2L), (progress.StartingPosition, progress.ThroughPosition, exact.Acknowledgment.Key.OperationId,
                    exact.Acknowledgment.AcceptedNativeRevision));
                await WithPairAsync(sourceCertificate, targetCertificate, Key(targetCertificate), Key(sourceCertificate), async (server, client, wire) =>
                {
                    var offering = DirectPeerPairingSession.OpenAsync(server, new(source, TimeProvider.System), actor.Source, actor.Target, wire);
                    var polling = DirectPeerPairingSession.OpenAsync(client, new(target, TimeProvider.System), actor.Target, actor.Source, wire);
                    await Task.WhenAll(offering, polling);
                    var pull = (await polling).PullNativeEditAsync(scope, progress.ThroughPosition, exact, receiver, wire, token);
                    var request = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                    var replay = JsonSerializer.Deserialize(request.Payload.AsSpan(), DirectNativeEditExchangeJson.Default.DirectNativeEditPoll);
                    Assert.Equal(exact, replay?.LatestAcknowledgment);
                    await Task.WhenAll(pull, (await offering).ServeNativeEditAsync(request, sender, wire));
                    return true;
                }, token);
                var stored = Assert.IsType<NativeEditDelivery>(MediaSuccess(await ((INativeEditOutbox)source).ReadNativeEditDeliveryAsync(actor.Library,
                    actor.Agreement, actor.Source.InstanceId, actor.Target.InstanceId, 1, token)));
                Assert.Equal(exact.Acknowledgment.AcceptedNativeRevision, stored.AcknowledgedNativeRevision);
                Assert.Equal(exact.Acknowledgment.ApprovalDigest, stored.Approval.ApprovedIntentDigest);
                Assert.Equal(!remove, targetWorker.IsPresent);
                if (remove)
                {
                    Assert.True(stored.Readback.WasRemoved);
                    Assert.Null(stored.Readback.Record);
                    var reservation = Assert.IsType<NativeEntityKey>(MediaSuccess(await ((INativeLibraryBindingStore)target).ReadNativeEntityKeyAsync(
                        actor.Library, actor.TargetCatalog, NativeEntityKind.Item, stableItem, token)));
                    Assert.Equal((targetWorker.Current.NativeKey, 2L), (reservation.NativeKey, reservation.LastObservedRevision));
                    Assert.Equal(sourceAudio, await File.ReadAllBytesAsync(sourceAudioPath, token));
                    Assert.Equal(targetAudio, await File.ReadAllBytesAsync(targetAudioPath, token));
                }
                else
                    Assert.Equal("Acknowledgment recovered", targetWorker.Current.Title);
                Assert.Equal(1, targetWorker.Writes);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Queues an exact approved local author mutation through the actual outbox.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit keeps private native edits off the authenticated channel until local approval finalizes.</remarks>
    private static async Task CommitNativeChannelAuthorEdit(LiteDbDesktopPlaylistStore source, DirectPeerPublicIdentity author,
        NativeEditChannelOwner worker, NativeApplyIntent edit, CancellationToken token)
    {
        var scope = new LibraryBatchScope(edit.Key.LibraryId, author.InstanceId);
        var context = new RequestContext(Guid.NewGuid(), author.InstanceId);
        var handler = new LibraryBatchHandlers(scope, source, new NativeLocalBatchPublisher(source, worker, new NativeEditChannelLegacyDenied()));
        MediaSuccess(await handler.HandleAsync(new SetLibraryBatchMode(true, 0), new(context, Guid.NewGuid()), token));
        MediaSuccess(await handler.StageAsync(new LibraryBatchChange.NativeMetadata(edit), new(context, edit.Key.OperationId), token));
        var review = MediaSuccess(await handler.HandleAsync(new GetLibraryBatchReview(), context, token));
        MediaSuccess(await handler.HandleAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value)), new(context, Guid.NewGuid()), token));
    }

    private sealed class NativeEditChannelLegacyDenied : IApprovedLibraryBatchPublisher
    {
        public Task<Outcome<LibraryBatchCommitReceipt>> PublishAsync(LibraryBatchScope scope, LibraryBatchReview approved, Guid operationId,
            CancellationToken token) => throw new InvalidOperationException("An approved local native edit used the legacy publisher.");
    }

    /// <summary>Models independent native owner effects and drops only the first wire acknowledgment after the physical write.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind separates network failure from independently verified metadata acceptance.</remarks>
    private sealed class NativeEditChannelOwner(NativeEntityRecord initial) : INativeLibraryWorker
    {
        private readonly Dictionary<NativeReplicaOperationKey, NativeMutationReadback> effects = [];
        internal NativeEntityRecord Current { get; private set; } = initial;
        internal int Writes { get; private set; }
        internal bool IsPresent { get; private set; } = true;
        internal Action? FirstWrite { get; set; }
        internal bool DropFirstApplyReply { get; set; }
        internal bool DeferApply { get; set; }
        internal bool RetainsRemovalOutcome { get; set; } = true;
        internal bool ReuseRemovedNativeKey { get; set; }
        internal bool ReuseRemovedIdentityDigest { get; set; }
        internal void ReplaceWithCompeting(NativeEntityRecord replacement)
        {
            Current = replacement;
            IsPresent = true;
        }
        internal void ObserveUnattributedRemoval() => IsPresent = false;

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            if (request.Operation == NativeWorkerOperation.Inspect)
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Inspection: new(new("2.14.1", "3.14", new string('A', 64),
                    true, true), new([], request.Locations.MusicRoot, [], "copy", "embedded"), [], IsPresent ? [Current] : [])));
            var approval = request.Approval!;
            var intent = approval.Intent;
            if (request.Operation == NativeWorkerOperation.ReadOutcome)
            {
                if (effects.TryGetValue(intent.Key, out var proof))
                    return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: proof));
                return Task.FromResult(!RetainsRemovalOutcome && !IsPresent && intent.Accepted is null
                    ? new NativeWorkerReply(NativeWorkerStatus.Conflict, "native-removal-readback-unattributed")
                    : new NativeWorkerReply(NativeWorkerStatus.Pending));
            }
            Assert.Equal(NativeWorkerOperation.Apply, request.Operation);
            if (DeferApply)
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Pending, "fixture-interrupted-before-apply"));
            if (intent.Before is { } before)
            {
                if (!IsPresent || Current.NativeKey != before.NativeKey || !string.Equals(Current.Title, before.Title, StringComparison.Ordinal))
                    return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Stale, "native-before-record-changed"));
                if (intent.Accepted is { } accepted)
                    Current = accepted;
            }
            else
            {
                if (IsPresent || intent.Accepted is not { } created)
                    return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Stale, "native-create-destination-occupied"));
                Current = created with
                {
                    NativeKey = ReuseRemovedNativeKey ? Current.NativeKey : Current.NativeKey + 1000,
                    IdentityDigest = ReuseRemovedIdentityDigest ? Current.IdentityDigest : new string('E', 64)
                };
            }
            IsPresent = intent.Accepted is not null;
            var observed = new NativeMutationReadback(Current.NativeKey, Current.Kind, IsPresent ? Current : null, !IsPresent,
                intent.Key, approval.ApprovedIntentDigest);
            if (IsPresent || RetainsRemovalOutcome)
                effects.Add(intent.Key, observed);
            Writes++;
            if (Writes == 1)
            {
                FirstWrite?.Invoke();
                if (DropFirstApplyReply)
                    return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Unavailable, Code: "fixture-applied-reply-lost"));
            }
            return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: observed));
        }
    }
}
