using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Copies a complete approved playlist group over mutual TLS and resumes its retained acknowledgment.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation binds the native playlist data plane to real Desktop app stores and both pinned peers.</remarks>
    [Fact]
    public async Task NativePlaylistGroupReplaysItsDurableAcknowledgmentAfterTheWireCloses()
    {
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("beets-native-playlist-transport-");
        try
        {
            var actor = new MediaStoreFixture(directory, new(Guid.NewGuid(), Key(sourceCertificate)), new(Guid.NewGuid(), Key(targetCertificate)));
            var both = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, both, both);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target, [.. Enumerable.Repeat((byte)1, 32)],
                [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(2));
            var digest = DirectPeerAgreementProof.GetTermsDigest(transcript);
            DirectNativeEditScope scope;
            DirectNativePlaylistAck committed;
            NativeDirectPlaylistDelivery[] editions;
            Guid itemId;
            RecordPlay play;
            PlaybackCheckpoint checkpoint;
            DirectPeerCatalogTarget sourceCatalog;
            var fixture = new NativeBaselineTransportFixture(new string('A', 64));
            var origin = Guid.NewGuid();
            var localAudio = Path.Combine(actor.SourceRoot, "single.flac");
            await File.WriteAllBytesAsync(localAudio, [1, 2, 3], token);
            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var endpoints = new MediaEndpoints(sourceCertificate, targetCertificate, new(source, TimeProvider.System), new(target, TimeProvider.System),
                    actor.Source, actor.Target);
                await PrepareOwnedMediaBaselineAsync(actor, source, target, endpoints, transcript,
                    Sign(sourceCertificate, actor.Source.InstanceId, digest, DirectPeerProofKind.Approve),
                    Sign(targetCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Approve), token);
                var store = (INativeLibraryBindingStore)source;
                var binding = Assert.IsType<NativeLibraryBinding>(MediaSuccess(await store.ReadNativeLibraryBindingAsync(source.StoreId, token)));
                var worker = await fixture.ExecuteAsync(new(NativeWorkerOperation.Inspect,
                    new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot)), token);
                var track = Assert.Single(worker.Inspection!.Items, row => row.RelativeAudioPath == "single.flac");
                var keys = MediaSuccess(await store.ReadNativeEntityKeysAsync(actor.Library, binding.LocalCatalogId, token));
                itemId = Assert.Single(keys, key => key.EntityKind == NativeEntityKind.Item && key.NativeKey == track.NativeKey).StableEntityId;
                var albumId = Assert.Single(keys, key => key.EntityKind == NativeEntityKind.Album).StableEntityId;
                sourceCatalog = new(actor.Agreement, binding.LocalCatalogId);
                var context = new RequestContext(Guid.NewGuid(), origin) { DirectCatalog = sourceCatalog };
                var dispatcher = new DirectPeerCatalogDispatcher(new RequestDispatcher.Builder().Build(), source, origin, binding.MusicRoot, new(source, fixture));
                var work = Assert.Single(MediaSuccess(await new DirectNativeMetadataReconciler(source, fixture).ReadPendingScopesAsync(actor.Source, token)));
                scope = work.Outbound;

                MediaSuccess(await dispatcher.SendAsync(new SetLibraryBatchMode(true, 0), Command(), token));
                var favorite = MediaSuccess(await dispatcher.QueryAsync(new GetFavorite(itemId), context, token));
                Assert.False(favorite.IsFavorite);
                foreach (var proposed in new[] { true, false, true })
                {
                    var staged = MediaSuccess(await dispatcher.SendAsync(new SetFavorite(itemId, proposed, favorite.Revision), Command(), token));
                    Assert.Equal(proposed, staged.IsFavorite);
                    Assert.True(staged.PendingSync);
                }
                foreach (var title in new[] { "First group playlist", "Second group playlist" })
                {
                    var captured = new PlaylistDraftSource.QueueSnapshot(source.StoreId, 1, [itemId, itemId]) { AlbumContexts = [albumId, null] };
                    var draft = MediaSuccess(await dispatcher.SendAsync(new CreatePlaylistDraft(captured), Command(), token));
                    MediaSuccess(await dispatcher.SendAsync(new SavePlaylist(draft.DraftId, title, draft.Revision, null), Command(), token));
                }
                Assert.Null(MediaSuccess(await source.ReadNextNativePlaylistFrameAsync(new(scope, 0, null), actor.Source, actor.Target, token)));
                var review = MediaSuccess(await dispatcher.QueryAsync(new GetLibraryBatchReview(), context, token));
                Assert.Equal(new[] { false, true, false }, review.Entries.Select(entry => entry.Change)
                    .OfType<LibraryBatchChange.Favorite>().Select(edit => edit.Before));
                var sealedCommit = MediaSuccess(await dispatcher.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value)), Command(), token));
                Assert.Equal(2, sealedCommit.Playlists.Length);
                var confirmed = MediaSuccess(await dispatcher.QueryAsync(new GetFavorite(itemId), context, token));
                Assert.True(confirmed.IsFavorite);
                Assert.False(confirmed.PendingSync);

                play = new(Guid.NewGuid(), itemId, new DateTimeOffset(2026, 12, 5, 14, 0, 0, TimeSpan.Zero));
                var entry = new QueueEntry(Guid.NewGuid(), itemId, albumId);
                checkpoint = new(Guid.NewGuid(), 1, 1, [entry], entry.EntryId, TimeSpan.Zero, false, RepeatMode.Off,
                    ActivePlay: new(play.PlayId, itemId, entry.EntryId), WasPlaying: true);
                var playback = new DirectCatalogPlayback(source, new(source, actor.Library, actor.SourceRoot, () => true),
                    actor.SourceRoot, new(source, fixture));
                Assert.Equal(new SharedPlaybackMedia(localAudio, true), MediaSuccess(await playback.ResolveAsync(sourceCatalog, itemId, token)));
                var firstPlay = MediaSuccess(await playback.SavePlayAsync(context.DirectCatalog!.Value, checkpoint, 0, play, token));
                Assert.True(firstPlay.PlayRecorded);
                Assert.Equal(firstPlay, MediaSuccess(await playback.SavePlayAsync(context.DirectCatalog.Value, checkpoint, 0, play, token)));
                Assert.IsType<Outcome<SharedPlaybackCheckpoint>.Conflict>(await playback.SavePlayAsync(context.DirectCatalog.Value, checkpoint, 0,
                    play with { PlayedAtUtc = play.PlayedAtUtc.AddSeconds(1) }, token));
                Assert.IsType<Outcome<SharedPlaybackCheckpoint>.Conflict>(await playback.SavePlayAsync(context.DirectCatalog.Value, checkpoint, 0,
                    play with { PlayId = Guid.NewGuid() }, token));
                var history = MediaSuccess(await dispatcher.QueryAsync(new GetListeningHistory(50), context, token));
                Assert.Equal(play.PlayedAtUtc, Assert.Single(history, item => item.PlayId == play.PlayId).PlayedAtUtc);

                (editions, committed) = await WithPairAsync(sourceCertificate, targetCertificate, Key(targetCertificate), Key(sourceCertificate),
                    async (server, client, wire) =>
                    {
                        var sender = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, actor.Source, actor.Target, wire);
                        var receiver = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, actor.Target, actor.Source, wire);
                        await Task.WhenAll(sender, receiver);
                        var correlation = Guid.NewGuid();
                        var poll = JsonSerializer.SerializeToUtf8Bytes(new DirectNativePlaylistPoll(scope, 0, null), DirectNativePlaylistJson.Default.DirectNativePlaylistPoll);
                        await client.WriteAsync(new(DirectPeerControlKind.NativePlaylistPoll, scope.AgreementId, correlation, [.. poll]), wire);
                        var first = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                        var offer = (await sender).ServeNativePlaylistAsync(first, source, wire);
                        var header = Assert.IsType<DirectPeerControlFrame>(await client.ReadAsync(wire));
                        Assert.Equal(DirectPeerControlKind.NativePlaylistHeader, header.Kind);
                        var length = DirectNativeBaselineWire.ReadHeader(header.Payload);
                        using var message = new MemoryStream();
                        while (message.Length < length.Length)
                        {
                            var next = Assert.IsType<DirectPeerControlFrame>(await client.ReadAsync(wire));
                            Assert.Equal(DirectPeerControlKind.NativePlaylistChunk, next.Kind);
                            message.Write(next.Payload.AsSpan()[DirectNativeBaselineWire.ChunkPrefix..]);
                        }
                        var frame = Assert.IsType<DirectNativePlaylistFrame>(JsonSerializer.Deserialize(message.ToArray(),
                            DirectNativePlaylistJson.Default.DirectNativePlaylistFrame));
                        Assert.Equal(2, frame.Editions.Length);
                        var listener = Assert.Single(Assert.IsType<NativeDirectListenerDelivery[]>(frame.Records));
                        Assert.Equal(itemId, Assert.IsType<ReplicaFavorite>(listener.Change.Entity).TrackId);
                        Assert.Equal(frame.Editions[0].Key.OperationId, listener.Key.OperationId);
                        Assert.Equal(frame.Editions[0].CatalogRevision, listener.CatalogRevision);
                        Assert.All(frame.Editions, edition => Assert.Equal(new Guid?[] { albumId, null }, edition.Playlist.Entries.Select(entry => entry.AlbumContextId)));
                        var accepted = MediaSuccess(await target.ApplyNativePlaylistFrameAsync(frame, actor.Target, actor.Source, token));
                        var acknowledgment = Assert.IsType<DirectNativePlaylistAck>(accepted.Acknowledgment);
                        Assert.Null(accepted.CompetingPlaylistId);
                        await client.DisposeAsync();
                        await Assert.ThrowsAnyAsync<IOException>(() => offer);
                        return (frame.Editions, acknowledgment);
                    }, token);

                CommandContext Command() => new(context, Guid.NewGuid());
            }

            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var progress = MediaSuccess(await target.ReadNativePlaylistProgressAsync(scope, actor.Target, actor.Source, token));
                Assert.Equal(committed, progress.LatestAcknowledgment);
                Assert.Equal(committed.CatalogRevision, progress.ThroughRevision);
                var reader = new LiteDbCatalogReader(target, actor.Library, actor.TargetRoot, () => true);
                var targetContext = new RequestContext(Guid.NewGuid(), origin) { DirectCatalog = new(actor.Agreement, actor.TargetCatalog) };
                var dispatcher = new DirectPeerCatalogDispatcher(new RequestDispatcher.Builder().Build(), target, origin, actor.TargetRoot, new(target, fixture));
                Assert.True(MediaSuccess(await dispatcher.QueryAsync(new GetFavorite(itemId), targetContext, token)).IsFavorite);
                Assert.Empty(MediaSuccess(await dispatcher.QueryAsync(new GetListeningHistory(50), targetContext, token)));
                var restored = MediaSuccess(await source.ReadCheckpointAsync(checkpoint.SessionId, token));
                Assert.Equal(checkpoint.ActivePlay, restored?.ActivePlay);
                foreach (var edition in editions)
                {
                    var published = MediaSuccess(await reader.ReadAsync(edition.Playlist.Version.PlaylistId, token));
                    Assert.Equal(edition.Playlist.Version, published.Version);
                    Assert.Equal(edition.Playlist.Name, published.Name);
                    Assert.True(edition.Playlist.Entries.SequenceEqual(published.Entries));
                }
                await WithPairAsync(sourceCertificate, targetCertificate, Key(targetCertificate), Key(sourceCertificate), async (server, client, wire) =>
                {
                    var offering = DirectPeerPairingSession.OpenAsync(server, new(source, TimeProvider.System), actor.Source, actor.Target, wire);
                    var polling = DirectPeerPairingSession.OpenAsync(client, new(target, TimeProvider.System), actor.Target, actor.Source, wire);
                    await Task.WhenAll(offering, polling);
                    var pull = (await polling).PullNativePlaylistAsync(new(scope, progress.ThroughRevision, progress.LatestAcknowledgment),
                        target, wire, token);
                    var request = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                    await Task.WhenAll(pull, (await offering).ServeNativePlaylistAsync(request, source, wire));
                    return true;
                }, token);
                var replay = MediaSuccess(await target.ReadNativePlaylistProgressAsync(scope, actor.Target, actor.Source, token));
                Assert.True(replay.ThroughRevision > progress.ThroughRevision);
                var receivedPlay = Assert.Single(MediaSuccess(await dispatcher.QueryAsync(new GetListeningHistory(50), targetContext, token)));
                Assert.Equal(new RecordedPlay(play.PlayId, play.TrackId, play.PlayedAtUtc, false), receivedPlay);
                Assert.Null(MediaSuccess(await source.ReadNextNativePlaylistFrameAsync(new(scope, replay.ThroughRevision, null), actor.Source, actor.Target, token)));

                var reverse = scope with { AuthorInstanceId = actor.Target.InstanceId, RecipientInstanceId = actor.Source.InstanceId };
                Assert.Null(MediaSuccess(await target.ReadNextNativePlaylistFrameAsync(new(reverse, 0, null), actor.Target, actor.Source, token)));

                var operation = Guid.NewGuid();
                var nextRevision = replay.ThroughRevision + 3;
                var incompatible = new DirectNativePlaylistFrame(scope, replay.ThroughRevision, nextRevision,
                    [.. editions.Select((edition, index) => edition with
                    {
                        Key = edition.Key with { OperationId = operation },
                        CatalogRevision = nextRevision,
                        Before = edition.Playlist.Version,
                        PreviousSha256 = index == 1 ? new string('E', 64) : DirectNativePlaylistJson.FingerprintEdition(edition.Playlist),
                        Playlist = edition.Playlist with
                        {
                            Version = edition.Playlist.Version with { Revision = edition.Playlist.Version.Revision + 1 },
                            Name = edition.Playlist.Name + " edited"
                        }
                    })]);
                var held = MediaSuccess(await target.ApplyNativePlaylistFrameAsync(incompatible, actor.Target, actor.Source, token));
                Assert.Equal(editions[1].Playlist.Version.PlaylistId, held.CompetingPlaylistId);
                Assert.Null(held.Acknowledgment);
                Assert.Equal(held, MediaSuccess(await target.ApplyNativePlaylistFrameAsync(incompatible, actor.Target, actor.Source, token)));
                Assert.Equal(replay, MediaSuccess(await target.ReadNativePlaylistProgressAsync(scope, actor.Target, actor.Source, token)));
                foreach (var edition in editions)
                    Assert.Equal(edition.Playlist.Name, MediaSuccess(await reader.ReadAsync(edition.Playlist.Version.PlaylistId, token)).Name);

                var revoked = Sign(targetCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Revoke);
                var sourceJournal = new DirectPeerAgreementJournal(source, TimeProvider.System);
                Assert.False(VerifyAccepted(await sourceJournal.RecordAsync(actor.Agreement, actor.Target, revoked, scope.AgreementRevision, token)).IsActive);
                var sourcePlayback = new DirectCatalogPlayback(source, new(source, actor.Library, actor.SourceRoot, () => true),
                    actor.SourceRoot, new(source, fixture));
                Assert.Equal(new SharedPlaybackMedia(localAudio, false), MediaSuccess(await sourcePlayback.ResolveAsync(sourceCatalog, itemId, token)));
                var afterRevocation = play with { PlayId = Guid.NewGuid(), PlayedAtUtc = play.PlayedAtUtc.AddSeconds(1) };
                var nextCheckpoint = checkpoint with
                {
                    CheckpointRevision = 2,
                    ActivePlay = checkpoint.ActivePlay! with { PlayId = afterRevocation.PlayId }
                };
                var local = MediaSuccess(await sourcePlayback.SavePlayAsync(sourceCatalog, nextCheckpoint, 1, afterRevocation, token));
                Assert.False(local.PlayRecorded);
                Assert.Null(local.Checkpoint.ActivePlay);
                Assert.Equal(local, MediaSuccess(await sourcePlayback.SavePlayAsync(sourceCatalog, nextCheckpoint, 1, afterRevocation, token)));
                var localScope = new LibraryBatchScope(actor.Library, actor.Source.InstanceId) { IsDirectPeer = true, NativeDirectCatalog = sourceCatalog };
                Assert.Equal(play.PlayId, Assert.Single(MediaSuccess(await source.ReadDirectNativeHistoryAsync(localScope, 50, token))).PlayId);
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
