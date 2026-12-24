using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native;
using LiteDB;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;
using static BeetsMan.Testing.CompleteReplicaDeliveryAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Verifies actual Direct TLS receipts, authored positions and durable stock and app records after reconnect.</summary>
    /// <remarks>2026-12-07: TEST-LIBRARYREPLICA-001#ac-mock-then-bind checks independent metadata and app record order.</remarks>
    /// <remarks>2026-12-12: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reads the acknowledgment from the author's persistent outbox.</remarks>
    [Fact]
    public async Task CompleteCopiesReplayListenerAndCatalogEffectsFromObservedPositions()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        var profile = directory.CreateSubdirectory("positioned-native-receiver");
        var sourceCatalog = Guid.NewGuid();
        var receivingCatalog = Guid.NewGuid();
        var worker = new NativeLibraryProcessClient(NativeCatalogRemovalIntegrationTests.CreateStockWorkerStartInfo);
        var authored = await SeedCompleteNativeOwnerAsync(directory, library, sourceCatalog, worker, privateOwner: false, token);
        var received = await SeedCompleteNativeOwnerAsync(profile, Guid.NewGuid(), Guid.NewGuid(), worker, privateOwner: true, token);
        var targetAudioRoot = profile.CreateSubdirectory("positioned-native-incoming").FullName;
        using var authorVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var recipientVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        Guid agreement;
        await using (var author = OpenCompleteNativeDesktop(authored, authorVault, worker, new SharedFileOutput()))
        await using (var recipient = OpenCompleteNativeDesktop(received, recipientVault, worker, new SharedFileOutput()))
        {
            var first = await OpenAsync(author, token);
            var second = await OpenAsync(recipient, token);
            agreement = await EnrollCompleteNativeOwnersAsync(first, second, sourceCatalog, receivingCatalog, targetAudioRoot, token);
            await DisableCompleteDiscoveryAsync(first, token);
            await DisableCompleteDiscoveryAsync(second, token);
        }

        var authorOwner = await ReadCompleteOwnerAsync(authored.Settings, sourceCatalog, token);
        var recipientOwner = await ReadCompleteOwnerAsync(received.Settings, receivingCatalog, token);
        const string firstTitle = "First positioned title";
        const string secondTitle = "Second positioned title";
        Effect[] expectedNative;
        var favoriteOperation = Guid.NewGuid();
        var historyOperation = Guid.NewGuid();
        var playlistOperation = Guid.NewGuid();
        var play = new RecordPlay(Guid.NewGuid(), CompleteTrackTwo, DateTimeOffset.UtcNow);
        CompletePlaylist playlist;
        await using (var offline = OpenCompleteNativeDesktop(authored, authorVault, worker, new SharedFileOutput()))
        {
            var active = Success(await offline.StartAsync(token));
            var bus = Assert.IsAssignableFrom<IRequestDispatcher>(active.Workspace);
            Assert.False((await ReadAsync(bus, token)).Discovery.IsRunning);
            var request = Request() with { DirectCatalog = new(agreement, sourceCatalog) };
            var scope = new CompleteDirectScope(bus, request, Assert.IsType<Guid>(active.PlaybackSessionId), authorOwner);
            var first = await ApproveCompleteTitleAsync(scope, CompleteTrackOne, firstTitle, worker, checkUnapproved: true, token);
            var second = await ApproveCompleteTitleAsync(scope, CompleteTrackOne, secondTitle, worker, checkUnapproved: false, token);
            Assert.True(first.Accepted && first.UnapprovedDenied && second.Accepted);
            expectedNative = [new(first.Operation, CompleteTrackOne), new(second.Operation, CompleteTrackOne)];
            var favorite = Success(await bus.QueryAsync(new GetFavorite(CompleteTrackOne), request, token));
            Assert.True(Success(await bus.SendAsync(new SetFavorite(CompleteTrackOne, true, favorite.Revision),
                new(request, favoriteOperation), token)).IsFavorite);
            Assert.Equal(play.PlayId, Success(await bus.SendAsync(play, new(request, historyOperation), token)).PlayId);
            playlist = await SaveCompletePlaylistAsync(bus, request, scope.Session,
                [CompleteTrackTwo, CompleteTrackOne, CompleteTrackTwo], [null, CompleteAlbum, null], "Positioned playlist", token, playlistOperation);
        }

        var favoriteId = LibraryRecordIdentity.Favorite(library, CompleteTrackOne);
        (long Position, Effect Effect)[] expectedApp;
        using (var authorState = new LiteDatabase(authored.Settings.DatabasePath))
        {
            var records = authorState.GetCollection<BsonDocument>("listening_records");
            var lists = authorState.GetCollection<BsonDocument>("catalog_playlists");
            expectedApp =
            [
                (records.FindById(favoriteId)["SourceRevision"].AsInt64, new(favoriteOperation, favoriteId)),
                (records.FindById(play.PlayId)["SourceRevision"].AsInt64, new(historyOperation, play.PlayId)),
                (lists.FindById(playlist.Receipt.PlaylistId)["SourceRevision"].AsInt64, new(playlistOperation, playlist.Receipt.PlaylistId))
            ];
        }

        using var senderStore = LiteDbDesktopPlaylistStore.Open(authored.Settings.DatabasePath, false);
        using var receiverStore = LiteDbDesktopPlaylistStore.Open(received.Settings.DatabasePath, false);
        using var sender = Success(await new DirectPeerIdentityService(senderStore.StoreId, senderStore, authorVault, TimeProvider.System).OpenAsync(token));
        using var receiver = Success(await new DirectPeerIdentityService(receiverStore.StoreId, receiverStore, recipientVault, TimeProvider.System).OpenAsync(token));
        var channel = new PositionedDirectPair(senderStore, receiverStore, sender, receiver);
        var senderEdits = new DirectNativeMetadataReconciler(senderStore, worker);
        INativeEditOutbox senderOutbox = senderStore;
        var countedWorker = new PositionedStockWorker(worker);
        var receiverEdits = new DirectNativeMetadataReconciler(receiverStore, countedWorker);
        var selected = Assert.Single(Success(await receiverEdits.ReadPendingScopesAsync(receiver.Identity, token)));
        var lane = selected.Inbound;
        Assert.Equal((library, agreement, sender.Identity.InstanceId, receiver.Identity.InstanceId),
            (lane.LibraryId, lane.AgreementId, lane.AuthorInstanceId, lane.RecipientInstanceId));
        Assert.NotEqual(Guid.Empty, lane.BaselineSnapshotId);
        var ownerScope = new LibraryBatchScope(library, receiver.Identity.InstanceId)
            { IsDirectPeer = true, NativeDirectCatalog = new(agreement, receivingCatalog) };
        Assert.Equal(CompleteOriginalTitles[0], (await ReadCompleteTitlesAsync(recipientOwner, countedWorker, token))[0]);
        Assert.False(Success(await receiverStore.ReadDirectNativeFavoriteAsync(ownerScope, CompleteTrackOne, token)).IsFavorite);
        Assert.DoesNotContain(Success(await receiverStore.ReadDirectNativeHistoryAsync(ownerScope, 10, token)), row => row.PlayId == play.PlayId);
        Assert.IsType<Outcome<PublishedPlaylist>.Invalid>(await receiverStore.ReadPublishedDirectNativePlaylistAsync(ownerScope, playlist.Receipt.PlaylistId, token));

        var editScope = ObservationScope(lane, "direct-native-edit");
        var nativeStart = Success(await receiverEdits.ReadInboundProgressAsync(lane, receiver.Identity, sender.Identity, token));
        var nativeReceipts = new List<Receipt>();
        var deliveredEdits = new List<DirectNativeEditAck>();
        foreach (var expectedTitle in new[] { firstTitle, secondTitle })
        {
            var progress = Success(await receiverEdits.ReadInboundProgressAsync(lane, receiver.Identity, sender.Identity, token));
            var poll = new DirectNativeEditPoll(lane, progress.ThroughPosition, progress.LatestAcknowledgment);
            var withheld = nativeReceipts.Count == 0;
            await channel.ExchangeAsync(DirectPeerControlKind.NativeEditPoll,
                JsonSerializer.SerializeToUtf8Bytes(poll, DirectNativeEditExchangeJson.Default.DirectNativeEditPoll),
                (server, frame) => server.ServeNativeEditAsync(frame, senderEdits, token),
                DirectPeerControlKind.NativeEditHeader, DirectPeerControlKind.NativeEditChunk, lane,
                async bytes =>
                {
                    var frame = Assert.IsType<DirectNativeEditFrame>(JsonSerializer.Deserialize(bytes, DirectNativeEditJson.Default.DirectNativeEditFrame));
                    var ack = Success(await receiverEdits.ApplyInboundAsync(frame, receiver.Identity, sender.Identity, token));
                    Assert.Equal(frame.Scope, ack.Scope);
                    Assert.Equal(poll.ReceivedThrough + 1, ack.Acknowledgment.Position);
                    Assert.Equal(expectedTitle, (await ReadCompleteTitlesAsync(recipientOwner, countedWorker, token))[0]);
                    var independentlyStored = Assert.IsType<DirectNativeEditAck>(Success(await receiverEdits.ReadInboundAcknowledgmentAsync(
                        lane, ack.Acknowledgment.Position, receiver.Identity, sender.Identity, token)));
                    Assert.Equal(ack, independentlyStored);
                    var intent = frame.Delivery.Approval.Intent;
                    nativeReceipts.Add(new(ObservationScope(ack.Scope, "direct-native-edit"), independentlyStored.Acknowledgment.Position,
                        new(independentlyStored.Acknowledgment.Key.OperationId, intent.StableEntityId), OwnerVerifiedBeforeAcknowledgment: true));
                    deliveredEdits.Add(independentlyStored);
                    return withheld ? null : (DirectPeerControlKind.NativeEditAcknowledgment,
                        JsonSerializer.SerializeToUtf8Bytes(ack, DirectNativeEditJson.Default.DirectNativeEditAck));
                }, token);
            if (withheld)
            {
                var outstanding = Assert.IsType<NativeEditDelivery>(Success(await senderOutbox.ReadNativeEditDeliveryAsync(
                    lane.LibraryId, lane.AgreementId, lane.AuthorInstanceId, lane.RecipientInstanceId, nativeReceipts[^1].Position, token)));
                Assert.Null(outstanding.AcknowledgedNativeRevision);
            }
        }

        var reloaded = new List<Receipt>();
        foreach (var row in nativeReceipts)
        {
            var result = Assert.IsType<DirectNativeEditAck>(Success(await receiverEdits.ReadInboundAcknowledgmentAsync(lane, row.Position,
                receiver.Identity, sender.Identity, token)));
            Assert.Equal(deliveredEdits[reloaded.Count], result);
            var edition = Assert.IsType<NativeEditDelivery>(Success(await senderOutbox.ReadNativeEditDeliveryAsync(
                lane.LibraryId, lane.AgreementId, lane.AuthorInstanceId, lane.RecipientInstanceId, row.Position, token)));
            Assert.Equal(result.Acknowledgment.Key, edition.Key);
            Assert.Equal(result.Acknowledgment.ApprovalDigest, edition.Approval.ApprovedIntentDigest);
            Assert.Equal(result.Acknowledgment.AcceptedNativeRevision, edition.AcknowledgedNativeRevision);
            reloaded.Add(new(ObservationScope(result.Scope, "direct-native-edit"), result.Acknowledgment.Position,
                new(result.Acknowledgment.Key.OperationId, edition.Approval.Intent.StableEntityId), OwnerVerifiedBeforeAcknowledgment: true));
        }
        var nativeEnd = Success(await receiverEdits.ReadInboundProgressAsync(lane, receiver.Identity, sender.Identity, token));
        Verify(new(nativeStart.ThroughPosition, nativeEnd.ThroughPosition, [.. nativeReceipts], [.. reloaded]), editScope,
            nativeStart.StartingPosition, expectedNative);
        Assert.Equal(expectedNative.Length, countedWorker.Writes);

        var appStart = Success(await receiverStore.ReadNativePlaylistProgressAsync(lane, receiver.Identity, sender.Identity, token));
        var appReceipts = new List<Receipt>();
        var replayedApp = new List<Receipt>();
        foreach (var expected in expectedApp)
        {
            var progress = Success(await receiverStore.ReadNativePlaylistProgressAsync(lane, receiver.Identity, sender.Identity, token));
            var poll = new DirectNativePlaylistPoll(lane, progress.ThroughRevision, progress.LatestAcknowledgment);
            var withheld = appReceipts.Count == 0;
            await channel.ExchangeAsync(DirectPeerControlKind.NativePlaylistPoll,
                JsonSerializer.SerializeToUtf8Bytes(poll, DirectNativePlaylistJson.Default.DirectNativePlaylistPoll),
                (server, frame) => server.ServeNativePlaylistAsync(frame, senderStore, token),
                DirectPeerControlKind.NativePlaylistHeader, DirectPeerControlKind.NativePlaylistChunk, lane,
                async bytes =>
                {
                    var frame = Assert.IsType<DirectNativePlaylistFrame>(JsonSerializer.Deserialize(bytes, DirectNativePlaylistJson.Default.DirectNativePlaylistFrame));
                    Assert.Equal(poll.ReceivedThrough, frame.PreviousRevision);
                    Assert.Equal(expected.Position, frame.CatalogRevision);
                    var receipt = Success(await receiverStore.ApplyNativePlaylistFrameAsync(frame, receiver.Identity, sender.Identity, token));
                    var ack = Assert.IsType<DirectNativePlaylistAck>(receipt.Acknowledgment);
                    var current = Success(await receiverStore.ReadNativePlaylistProgressAsync(lane, receiver.Identity, sender.Identity, token));
                    Assert.Equal((frame.CatalogRevision, ack), (current.ThroughRevision, current.LatestAcknowledgment));
                    var effect = await ReadAppEffectAsync(frame);
                    appReceipts.Add(new(ObservationScope(ack.Scope, "direct-app-records"), ack.CatalogRevision, effect, OwnerVerifiedBeforeAcknowledgment: true));
                    var retry = Success(await receiverStore.ApplyNativePlaylistFrameAsync(frame, receiver.Identity, sender.Identity, token));
                    Assert.Equal(ack, retry.Acknowledgment);
                    replayedApp.Add(new(ObservationScope(retry.Acknowledgment!.Scope, "direct-app-records"), retry.Acknowledgment.CatalogRevision,
                        await ReadAppEffectAsync(frame), OwnerVerifiedBeforeAcknowledgment: true));
                    return withheld ? null : (DirectPeerControlKind.NativePlaylistAcknowledgment,
                        JsonSerializer.SerializeToUtf8Bytes(ack, DirectNativePlaylistJson.Default.DirectNativePlaylistAck));
                }, token);
            if (withheld)
            {
                var outstanding = Assert.IsType<DirectNativePlaylistFrame>(Success(await senderStore.ReadNextNativePlaylistFrameAsync(poll,
                    sender.Identity, receiver.Identity, token)));
                Assert.Equal(appReceipts[^1].Position, outstanding.CatalogRevision);
            }
        }
        var appEnd = Success(await receiverStore.ReadNativePlaylistProgressAsync(lane, receiver.Identity, sender.Identity, token));
        VerifyAuthoredPositions(new(appStart.ThroughRevision, appEnd.ThroughRevision, [.. appReceipts], [.. replayedApp]),
            ObservationScope(lane, "direct-app-records"), appStart.ThroughRevision, expectedApp);
        var noRemaining = Success(await senderStore.ReadNextNativePlaylistFrameAsync(new(lane, appEnd.ThroughRevision, appEnd.LatestAcknowledgment),
            sender.Identity, receiver.Identity, token));
        Assert.Null(noRemaining);

        async Task<Effect> ReadAppEffectAsync(DirectNativePlaylistFrame frame)
        {
            if (frame.Editions.Length != 0)
            {
                Assert.Empty(frame.Records ?? []);
                var edition = Assert.Single(frame.Editions);
                var owner = Success(await receiverStore.ReadPublishedDirectNativePlaylistAsync(ownerScope, playlist.Receipt.PlaylistId, token));
                Assert.Equal(playlist.Receipt.Revision, owner.Version.Revision);
                Assert.Equal(playlist.Entries.ToArray(), owner.Entries.ToArray());
                return new(edition.Key.OperationId, edition.Playlist.Version.PlaylistId);
            }

            var record = Assert.Single(frame.Records ?? []);
            if (record.Change.Kind == CatalogEntityKind.Favorite)
            {
                var owner = Success(await receiverStore.ReadDirectNativeFavoriteAsync(ownerScope, CompleteTrackOne, token));
                Assert.True(owner.IsFavorite);
                Assert.False(owner.PendingSync);
            }
            else
            {
                Assert.Equal(CatalogEntityKind.Play, record.Change.Kind);
                var owner = Assert.Single(Success(await receiverStore.ReadDirectNativeHistoryAsync(ownerScope, 10, token)), item => item.PlayId == play.PlayId);
                Assert.Equal((play.TrackId, play.PlayedAtUtc, false), (owner.TrackId, owner.PlayedAtUtc, owner.PendingSync));
            }
            return new(record.Key.OperationId, record.Change.RecordId);
        }
    }

    private static Scope ObservationScope(DirectNativeEditScope value, string lane) =>
        new(value.LibraryId, value.AgreementId, value.BaselineSnapshotId, value.AuthorInstanceId, value.RecipientInstanceId, lane);

    private sealed class PositionedStockWorker(INativeLibraryWorker actual) : INativeLibraryWorker
    {
        internal int Writes { get; private set; }

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            if (request.Operation == NativeWorkerOperation.Apply)
                Writes++;
            return actual.ExecuteAsync(request, token);
        }
    }

    private sealed class PositionedDirectPair(LiteDbDesktopPlaylistStore senderStore, LiteDbDesktopPlaylistStore receiverStore,
        DirectPeerIdentityLease sender, DirectPeerIdentityLease receiver)
    {
        internal Task<bool> ExchangeAsync(DirectPeerControlKind pollKind, byte[] request,
            Func<DirectPeerPairingSession, DirectPeerControlFrame, Task> serve, DirectPeerControlKind headerKind,
            DirectPeerControlKind chunkKind, DirectNativeEditScope scope,
            Func<byte[], Task<(DirectPeerControlKind Kind, byte[] Body)?>> receive, CancellationToken token) =>
            DirectPeerControlChannelTests.WithPairAsync(sender.Certificate, receiver.Certificate, receiver.Identity.SubjectPublicKeyInfo,
                sender.Identity.SubjectPublicKeyInfo, async (server, client, wire) =>
                {
                    var author = DirectPeerPairingSession.OpenAsync(server, new(senderStore, TimeProvider.System), sender.Identity, receiver.Identity, wire);
                    var recipient = DirectPeerPairingSession.OpenAsync(client, new(receiverStore, TimeProvider.System), receiver.Identity, sender.Identity, wire);
                    await Task.WhenAll(author, recipient);
                    var correlation = Guid.NewGuid();
                    await client.WriteAsync(new(pollKind, scope.AgreementId, correlation, [.. request]), wire);
                    var incoming = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                    Assert.Equal((pollKind, scope.AgreementId, correlation), (incoming.Kind, incoming.ScopeId, incoming.CorrelationId));
                    var sending = serve(await author, incoming);
                    var bytes = await ReadAuthorizedBodyAsync(client, scope, correlation, headerKind, chunkKind, wire);
                    if (await receive(bytes) is { } acknowledgment)
                    {
                        await client.WriteAsync(new(acknowledgment.Kind, scope.AgreementId, correlation, [.. acknowledgment.Body]), wire);
                        await sending;
                    }
                    else
                    {
                        await client.DisposeAsync();
                        await Assert.ThrowsAnyAsync<IOException>(() => sending);
                    }
                    return true;
                }, token);

        private static async Task<byte[]> ReadAuthorizedBodyAsync(DirectPeerControlChannel client, DirectNativeEditScope scope, Guid correlation,
            DirectPeerControlKind headerKind, DirectPeerControlKind chunkKind, CancellationToken token)
        {
            var header = DirectNativeBaselineWire.ReadHeader(await ReadFrameAsync(headerKind));
            Assert.Equal(scope.BaselineSnapshotId, header.SnapshotId);
            var body = new byte[header.Length];
            for (var offset = 0; offset < body.Length;)
            {
                var chunk = await ReadFrameAsync(chunkKind);
                Assert.True(DirectNativeBaselineWire.IsExpectedChunk(chunk, offset, body.Length));
                var length = chunk.Length - DirectNativeBaselineWire.ChunkPrefix;
                chunk.AsSpan(DirectNativeBaselineWire.ChunkPrefix, length).CopyTo(body.AsSpan(offset));
                offset += length;
            }
            Assert.Equal(header.Sha256, Convert.ToHexString(SHA256.HashData(body)));
            return body;

            async Task<ImmutableArray<byte>> ReadFrameAsync(DirectPeerControlKind kind)
            {
                var frame = Assert.IsType<DirectPeerControlFrame>(await client.ReadAsync(token));
                Assert.Equal((kind, scope.AgreementId, correlation), (frame.Kind, frame.ScopeId, frame.CorrelationId));
                return frame.Payload;
            }
        }
    }
}
