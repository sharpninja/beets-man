using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Uses the selected native CQRS routes for ordinary drafts, queue auto-save and mixed sealed review.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind binds contextual occurrences to the signed Direct owner and real LiteDB.</remarks>
    [Fact]
    public async Task SelectedNativePlaylistAndQueuePreserveOccurrencesAndMixedApproval()
    {
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("beets-native-playlist-commands-");
        try
        {
            var actor = new MediaStoreFixture(directory, new(Guid.NewGuid(), Key(sourceCertificate)), new(Guid.NewGuid(), Key(targetCertificate)));
            var both = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, both, both);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target, [.. Enumerable.Repeat((byte)1, 32)],
                [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(2));
            var digest = DirectPeerAgreementProof.GetTermsDigest(transcript);
            using var source = actor.OpenSource();
            using var target = actor.OpenTarget();
            var endpoints = new MediaEndpoints(sourceCertificate, targetCertificate, new(source, TimeProvider.System), new(target, TimeProvider.System),
                actor.Source, actor.Target);
            await PrepareOwnedMediaBaselineAsync(actor, source, target, endpoints, transcript,
                Sign(sourceCertificate, actor.Source.InstanceId, digest, DirectPeerProofKind.Approve),
                Sign(targetCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Approve), token);

            var store = (INativeLibraryBindingStore)source;
            var binding = Assert.IsType<NativeLibraryBinding>(MediaSuccess(await store.ReadNativeLibraryBindingAsync(source.StoreId, token)));
            var locations = new NativeLibraryLocations(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot);
            var stock = await new NativeBaselineTransportFixture(new string('A', 64)).ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token);
            var item = Assert.Single(stock.Inspection!.Items, row => row.RelativeAudioPath == "single.flac");
            var keys = MediaSuccess(await store.ReadNativeEntityKeysAsync(actor.Library, binding.LocalCatalogId, token));
            var track = Assert.Single(keys, key => key.EntityKind == NativeEntityKind.Item && key.NativeKey == item.NativeKey).StableEntityId;
            var album = Assert.Single(keys, key => key.EntityKind == NativeEntityKind.Album).StableEntityId;
            var owner = new NativeEditChannelOwner(item);
            var selection = new DirectPeerCatalogTarget(actor.Agreement, binding.LocalCatalogId);
            var ownerScope = new LibraryBatchScope(actor.Library, actor.Source.InstanceId) { IsDirectPeer = true, NativeDirectCatalog = selection };
            var appOrigin = Guid.NewGuid();
            Assert.NotEqual(actor.Source.InstanceId, appOrigin);
            var context = new RequestContext(Guid.NewGuid(), appOrigin) { DirectCatalog = selection };
            var session = source.StoreId;
            DirectPeerCatalogDispatcher dispatcher = null!;
            var output = new PluginWorkerIntegrationTests.TestPlaybackOutput();
            var player = new PlaybackSessionHandlers(new(session, 0, new(0, [], true), PlaybackCapabilities.Transport, TransportStatus.Stopped),
                DeckId.A, output, source, sharedQueuePlaylists: selected => dispatcher.QueueFor(selected));
            dispatcher = new(player.Register(new RequestDispatcher.Builder()).Build(), source, appOrigin, binding.MusicRoot, new(source, owner));

            Assert.IsType<Outcome<PlaylistDraft>.Invalid>(await dispatcher.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.Empty()),
                new(context with { OriginInstanceId = actor.Source.InstanceId }, Guid.NewGuid()), token));
            var draft = await CreateDraftAsync();
            Assert.Equal(new PlaylistDraftCatalogScope(actor.Library, binding.LocalCatalogId), draft.CatalogScope);
            Assert.Equal(PlaylistDraftScopeState.Verified, draft.ScopeState);
            Assert.Equal(new Guid?[] { album, null }, draft.Entries.Select(entry => entry.AlbumContextId));
            Assert.Equal(album, draft.NativeOccurrences[0].Album?.StableEntityId);
            Assert.Null(draft.NativeOccurrences[1].Album);
            var saveContext = Command();
            var save = new SavePlaylist(draft.DraftId, "Drive sequence", draft.Revision, null);
            var first = MediaSuccess(await dispatcher.SendAsync(save, saveContext, token));
            Assert.Equal(first, MediaSuccess(await dispatcher.SendAsync(save, saveContext, token)));
            Assert.Equal(draft.Entries, (await PublishedAsync(first.PlaylistId)).Entries);
            var admitted = Assert.Single(await DeliveryAsync());
            Assert.Equal(actor.Source.InstanceId, admitted.Key.OriginInstanceId);
            Assert.Equal(actor.Target.InstanceId, admitted.RecipientInstanceId);
            Assert.IsType<Outcome<ImmutableArray<NativeDirectPlaylistDelivery>>.Invalid>(
                await source.ReadDirectNativePlaylistDeliveryAsync(ownerScope, appOrigin, 0, token));
            Assert.IsType<Outcome<PublishedPlaylist>.Invalid>(await dispatcher.QueryAsync(new GetPublishedPlaylist(first.PlaylistId),
                context with { DirectCatalog = new(actor.Agreement, Guid.NewGuid()) }, token));

            var loaded = MediaSuccess(await dispatcher.SendAsync(new LoadPlaylistQueue(session, first.PlaylistId, first.Revision), Command(), token));
            Assert.Equal(new Guid?[] { album, null }, loaded.Queue.Entries.Select(entry => entry.AlbumContextId));
            var queue = MediaSuccess(await dispatcher.SendAsync(new EditQueue(session, new QueueEdit.Reorder([.. loaded.Queue.Entries.Reverse().Select(entry => entry.EntryId)]),
                loaded.Queue.QueueRevision, first.Revision), Command(), token));
            Assert.Equal(QueueSaveStatus.Saved, queue.Queue.SaveStatus);
            var checkpoint = Assert.IsType<PlaybackCheckpoint>(MediaSuccess(await source.ReadCheckpointAsync(session, token)));
            Assert.Equal(new Guid?[] { null, album }, checkpoint.Queue.Select(entry => entry.AlbumContextId));
            Assert.Equal(new Guid?[] { null, album }, (await PublishedAsync(first.PlaylistId)).Entries.Select(entry => entry.AlbumContextId));

            var mode = MediaSuccess(await dispatcher.SendAsync(new SetLibraryBatchMode(true, 0), Command(), token));
            Assert.NotNull(mode.BatchId);
            var titleBeforeBatch = owner.Current.Title;
            var playlistBeforeBatch = (await PublishedAsync(first.PlaylistId)).Name;
            var staleDraft = MediaSuccess(await dispatcher.QueryAsync(new GetPlaylistDraft(draft.DraftId), context, token));
            Assert.Equal(first.Revision, staleDraft.BasePlaylist?.Revision);
            Assert.NotNull(MediaSuccess(await dispatcher.SendAsync(
                new SavePlaylist(staleDraft.DraftId, "Stale review", staleDraft.Revision, first.Revision), Command(), token)).LocalBatch);
            var raw = MediaSuccess(await dispatcher.QueryAsync(new GetTrackTags(track), context, token));
            Assert.NotNull(MediaSuccess(await dispatcher.SendAsync(new EditTrackTags(track,
                ImmutableDictionary<string, string?>.Empty.Add("title", "This must not apply"), raw.CatalogRevision), Command(), token)).LocalBatch);
            var staleReview = MediaSuccess(await dispatcher.QueryAsync(new GetLibraryBatchReview(), context, token));
            Assert.IsType<Outcome<LibraryBatchCommitReceipt>.Conflict>(await dispatcher.SendAsync(
                new CommitLibraryBatch(new(staleReview.Version, staleReview.ReviewId!.Value)), Command(), token));
            Assert.Equal(0, owner.Writes);
            Assert.Equal(2, (await DeliveryAsync()).Length);
            MediaSuccess(await dispatcher.SendAsync(new RevertLibraryBatch(staleReview.Version), Command(), token));
            var emptyReview = MediaSuccess(await dispatcher.QueryAsync(new GetLibraryBatchReview(), context, token));
            Assert.Empty(emptyReview.Entries);
            Assert.Null(emptyReview.ReviewId);
            var emptyCommit = await dispatcher.SendAsync(new CommitLibraryBatch(new(emptyReview.Version, staleReview.ReviewId!.Value)), Command(), token);
            Assert.False(emptyCommit is Outcome<LibraryBatchCommitReceipt>.Success);
            Assert.Equal(titleBeforeBatch, owner.Current.Title);
            Assert.Equal(playlistBeforeBatch, (await PublishedAsync(first.PlaylistId)).Name);
            Assert.Equal(2, (await DeliveryAsync()).Length);
            Assert.Equal(0, await NativeHeadAsync());

            var privateDraft = await CreateDraftAsync();
            var named = new SavePlaylist(privateDraft.DraftId, "Mixed review", privateDraft.Revision, null);
            var staged = MediaSuccess(await dispatcher.SendAsync(named, Command(), token));
            Assert.NotNull(staged.LocalBatch);
            var observed = MediaSuccess(await dispatcher.QueryAsync(new GetTrackTags(track), context, token));
            var tag = new EditTrackTags(track, ImmutableDictionary<string, string?>.Empty.Add("title", "Mixed title"), observed.CatalogRevision);
            Assert.NotNull(MediaSuccess(await dispatcher.SendAsync(tag, Command(), token)).LocalBatch);
            var stars = MediaSuccess(await dispatcher.QueryAsync(new GetTrackRating(track), context, token));
            Assert.NotNull(MediaSuccess(await dispatcher.SendAsync(new SetTrackRating(track, stars.TrackRevision, 4), Command(), token)).Stage);
            var review = MediaSuccess(await dispatcher.QueryAsync(new GetLibraryBatchReview(), context, token));
            Assert.Equal(3, review.Entries.Length);
            Assert.Equal(0, owner.Writes);
            Assert.Equal(2, (await DeliveryAsync()).Length);
            Assert.Equal(0, await NativeHeadAsync());
            var commitContext = Command();
            var approval = new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value));
            owner.DropFirstApplyReply = true;
            Assert.IsType<Outcome<LibraryBatchCommitReceipt>.DependencyFailure>(await dispatcher.SendAsync(approval, commitContext, token));
            Assert.Equal(1, owner.Writes);
            Assert.Equal(2, (await DeliveryAsync()).Length);
            Assert.Equal(0, await NativeHeadAsync());
            Assert.NotNull(MediaSuccess(await dispatcher.QueryAsync(new GetTrackRating(track), context, token)).Stage);
            var result = MediaSuccess(await dispatcher.SendAsync(approval, commitContext, token));
            var replay = MediaSuccess(await dispatcher.SendAsync(approval, commitContext, token));
            Assert.Equal((result.LibraryId, result.Version, result.OperationId, result.CatalogRevision),
                (replay.LibraryId, replay.Version, replay.OperationId, replay.CatalogRevision));
            Assert.Equal(result.Playlists.ToArray(), replay.Playlists.ToArray());
            Assert.Equal(1, owner.Writes);
            Assert.Equal("Mixed title", owner.Current.Title);
            var acceptedStars = MediaSuccess(await dispatcher.QueryAsync(new GetTrackRating(track), context, token));
            Assert.Equal(4, acceptedStars.Rating);
            Assert.Null(acceptedStars.Stage);
            Assert.True(acceptedStars.TrackRevision > stars.TrackRevision + 1);
            Assert.Equal(1, await NativeHeadAsync());
            var published = Assert.Single(result.Playlists).Version;
            Assert.Equal("Mixed review", (await PublishedAsync(published.PlaylistId)).Name);
            var rebound = MediaSuccess(await dispatcher.QueryAsync(new GetPlaylistDraft(privateDraft.DraftId), context, token));
            Assert.Equal(published, rebound.BasePlaylist);
            var final = await DeliveryAsync();
            Assert.Equal(3, final.Length);
            Assert.Equal(result.CatalogRevision, final[^1].CatalogRevision);

            CommandContext Command() => new(context, Guid.NewGuid());
            async Task<PlaylistDraft> CreateDraftAsync() => MediaSuccess(await dispatcher.SendAsync(
                new CreatePlaylistDraft(new PlaylistDraftSource.QueueSnapshot(session, 1, [track, track]) { AlbumContexts = [album, null] }), Command(), token));
            async Task<PublishedPlaylist> PublishedAsync(Guid id) => MediaSuccess(await dispatcher.QueryAsync(new GetPublishedPlaylist(id), context, token));
            async Task<ImmutableArray<NativeDirectPlaylistDelivery>> DeliveryAsync() =>
                MediaSuccess(await source.ReadDirectNativePlaylistDeliveryAsync(ownerScope, actor.Target.InstanceId, 0, token));
            async Task<long> NativeHeadAsync() => MediaSuccess(await ((INativeEditOutbox)source).ReadNativeEditDeliveryPositionAsync(
                actor.Library, actor.Agreement, actor.Source.InstanceId, token));
        }
        finally { directory.Delete(recursive: true); }
    }
}
