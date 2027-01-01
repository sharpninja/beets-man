using System.Collections.Immutable;
using System.Net;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Reopens locally accepted named and queue-backed editions, then delivers them and an approved batch once.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind preserves duplicate Item occurrences, distinct Album context, private review and lost Host replies.</remarks>
    /// <remarks>2026-12-31: Follow both saved Album-context choices from Desktop and Host publication through reopened playback for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    [Fact]
    public async Task RegisteredNativePlaylistsPublishOfflineAndReconcileAfterClose()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-registered-native-playlists-");
        try
        {
            var files = Prepare(root.FullName);
            var native = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var source = new RegisteredMetadataOwner(native.Inspection!);
            var author = new RegisteredMetadataOwner(nativeKeyStart: 200);
            var recipient = new RegisteredMetadataOwner(nativeKeyStart: 400);
            var authorFiles = RegisteredDesktopFiles.Create(root.FullName, Desktop);
            var recipientFiles = RegisteredDesktopFiles.Create(root.FullName, OtherDesktop);
            using var hostStore = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock());
            var left = await ApproveRegisteredMetadataAsync(hostStore, Desktop, Agreement, token);
            var right = await ApproveRegisteredMetadataAsync(hostStore, OtherDesktop, Guid.NewGuid(), token);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            var capture = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, source, hostStore);
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(hostStore);
            builder.Services.AddSingleton(capture);
            builder.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, capture, hostStore));
            builder.Services.AddSingleton(new HostRegisteredNativeEdits(Library, files.Locations, source, hostStore));
            await using var web = builder.Build();
            web.MapNativeReplicaEnrollment();
            web.MapRegisteredNativeBaseline();
            web.MapRegisteredNativeEdits();
            await web.StartAsync(token);
            var endpoint = new Uri(web.Urls.Single());
            using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            using var dropping = new HttpClient(new LoseFirstRegisteredPlaylistReply(LoopbackHttpsFixture.CreateClientHandler(certificate)));
            var send = new HttpRegisteredNativeEditsHost(dropping, endpoint, Library, Desktop, new MetadataToken(Desktop));
            var receive = new HttpRegisteredNativeEditsHost(client, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
            await InstallRegisteredMetadataBaselineAsync(authorFiles, author, client, endpoint, left, token);
            await InstallRegisteredMetadataBaselineAsync(recipientFiles, recipient, client, endpoint, right, token);

            var context = new RequestContext(Guid.NewGuid(), Desktop);
            var session = Guid.NewGuid();
            PlaylistSavedReceipt original;
            PlaylistEntry[] reordered;
            LibraryBatchCommitReceipt committed;
            SubmitRegisteredNativePlaylist withheld;
            PlaylistDraft initialDraft;
            Guid queueOperation;
            NativeLibraryBinding selectedBinding;
            ImmutableArray<NativeEntityKey> selectedKeys;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            {
                var (routes, authority, owner) = await OpenRegisteredPlaylistRoutes(desktop, Desktop, session, author, token);
                selectedBinding = authority.Binding;
                var nativeMaps = (INativeLibraryBindingStore)desktop;
                selectedKeys = DesktopAccepted(await nativeMaps.ReadNativeEntityKeysAsync(Library, selectedBinding.LocalCatalogId, token));
                Assert.Null(DesktopAccepted(await nativeMaps.ReadNativeEntityKeyAsync(Library, Guid.NewGuid(), NativeEntityKind.Item, StableItem, token)));
                var unavailable = new RegisteredNativeCatalogPlaylists(desktop, Library, Desktop, new LegacyPlaylistsDenied(),
                    new LegacyPlaylistsDenied(), _ => false);
                Assert.IsType<Outcome<PublishedPlaylist>.Conflict>(await unavailable.ReadAsync(SavedPlaylist, token));
                var draft = DesktopAccepted(await routes.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.QueueSnapshot(session, 1,
                    [StableItem, StableItem]) { AlbumContexts = [StableAlbum, null] }), Command(), token));
                initialDraft = draft;
                Assert.Equal(PlaylistDraftScopeState.Verified, draft.ScopeState);
                Assert.Equal(new Guid?[] { StableAlbum, null }, draft.Entries.Select(entry => entry.AlbumContextId));
                var save = new SavePlaylist(draft.DraftId, "Local sequence", draft.Revision, null);
                Assert.NotEqual(save.Name, draft.Name);
                var saveKey = Command();
                original = DesktopAccepted(await routes.SendAsync(save, saveKey, token));
                Assert.Equal(draft.Revision + 2L, original.DraftRevision);
                Assert.Equal(original, DesktopAccepted(await routes.SendAsync(save, saveKey, token)));
                Assert.Null(Result(await hostStore.ReadPlaylistAsync(Library, original.PlaylistId, token)));
                var first = Assert.IsType<RegisteredNativePlaylistDelivery>(DesktopAccepted(await desktop.ReadRegisteredNativePlaylistOutboundAsync(authority, token)));
                withheld = new(authority.Access, first);
                var foreign = first.Author with { LocalCatalogId = Guid.NewGuid() };
                var denied = Assert.IsType<Outcome<PlaylistDraft?>.Conflict>(await desktop.EditRegisteredPlaylistDraftAsync<PlaylistDraft?>(foreign, false,
                    repositories => new Outcome<PlaylistDraft?>.Success(repositories.Drafts.Find(draft.DraftId)), token));
                Assert.Equal("registered-native-playlist-scope-changed", denied.Code);
                Assert.Null(DesktopAccepted(await desktop.ReadDraftAsync(draft.DraftId, token)));
                var loaded = DesktopAccepted(await routes.SendAsync(new LoadPlaylistQueue(session, original.PlaylistId, original.Revision), Command(), token));
                var queueCommand = Command();
                queueOperation = queueCommand.OperationId;
                var queue = DesktopAccepted(await routes.SendAsync(new EditQueue(session,
                    new QueueEdit.Reorder([.. loaded.Queue.Entries.Reverse().Select(entry => entry.EntryId)]),
                    loaded.Queue.QueueRevision, original.Revision), queueCommand, token));
                Assert.Equal(QueueSaveStatus.Saved, queue.Queue.SaveStatus);
                reordered = draft.Entries.Reverse().ToArray();
                Assert.Equal(reordered, DesktopAccepted(await owner.ReadAsync(original.PlaylistId, token)).Entries.ToArray());
                var checkpoint = Assert.IsType<PlaybackCheckpoint>(DesktopAccepted(await owner.ReadCheckpointAsync(session, token)));
                Assert.Equal(first.Author, checkpoint.PlaylistBacking!.RegisteredCatalog);
                Assert.Equal(reordered.Select(entry => entry.EntryId), checkpoint.Queue.Select(entry => entry.EntryId));

                DesktopAccepted(await routes.SendAsync(new SetLibraryBatchMode(true, 0), Command(), token));
                var privateDraft = DesktopAccepted(await routes.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.Empty()), Command(), token));
                var named = new SavePlaylist(privateDraft.DraftId, "Reviewed locally", privateDraft.Revision, null);
                Assert.NotNull(DesktopAccepted(await routes.SendAsync(named, Command(), token)).LocalBatch);
                var review = DesktopAccepted(await routes.QueryAsync(new GetLibraryBatchReview(), context, token));
                Assert.Equal(first.Author, Assert.IsType<LibraryBatchChange.Playlist>(Assert.Single(review.Entries).Change).RegisteredCatalog);
                Assert.Equal(first.Operation, DesktopAccepted(await desktop.ReadRegisteredNativePlaylistOutboundAsync(authority, token))!.Operation);
                committed = DesktopAccepted(await routes.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value),
                    KeepModeEnabled: false), Command(), token));
                var published = Assert.Single(committed.Playlists).Version;
                Assert.Equal("Reviewed locally", DesktopAccepted(await owner.ReadAsync(published.PlaylistId, token)).Name);
                Assert.Null(Result(await hostStore.ReadPlaylistAsync(Library, published.PlaylistId, token)));

                Assert.IsType<Outcome<RegisteredNativePlaylistReceipt>.Invalid>(await receive.SubmitPlaylistAsync(withheld, token));
                Assert.IsType<Outcome<RegisteredNativePlaylistReceipt>.DependencyFailure>(await send.SubmitPlaylistAsync(withheld, token));
                Assert.Equal(1L, Result(await hostStore.ReadPlaylistAsync(Library, original.PlaylistId, token))!.Revision);
            }

            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            using (var peer = LiteDbDesktopPlaylistStore.Open(recipientFiles.Store, false))
            {
                var (_, authority, owner) = await OpenRegisteredPlaylistRoutes(desktop, Desktop, session, author, token);
                var (_, _, remote) = await OpenRegisteredPlaylistRoutes(peer, OtherDesktop, session, recipient, token);
                var restored = Assert.IsType<PlaybackCheckpoint>(DesktopAccepted(await owner.ReadCheckpointAsync(session, token)));
                Assert.Equal(withheld.Delivery.Author, restored.PlaylistBacking!.RegisteredCatalog);
                Assert.Equal(reordered, DesktopAccepted(await owner.ReadAsync(original.PlaylistId, token)).Entries.ToArray());
                var firstReceipt = DesktopAccepted(await send.SubmitPlaylistAsync(withheld, token));
                Assert.Equal(authority.Position + 1, firstReceipt.HostPosition);
                var changedGroup = withheld.Delivery.Changes.Select(change => change with { Accepted = change.Accepted with { Name = "Substituted" } }).ToArray();
                Assert.IsType<Outcome<RegisteredNativePlaylistReceipt>.Conflict>(await send.SubmitPlaylistAsync(
                    withheld with { Delivery = withheld.Delivery with { Changes = changedGroup } }, token));
                for (var count = 0; count < 3; count++)
                    Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(desktop, author, send, Desktop, token)));
                var applied = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(peer, recipient, receive, OtherDesktop, token)));
                Assert.Equal(authority.Position + 3, applied.State.Cursor);
                Assert.Null(DesktopAccepted(await desktop.ReadRegisteredNativePlaylistOutboundAsync(authority, token)));
                Assert.Null(DesktopAccepted(await peer.ReadRegisteredNativePlaylistOutboundAsync(
                    DesktopAccepted(await peer.ReadRegisteredNativeEditAuthorityAsync(Library, OtherDesktop, token))!, token)));
                var hostVersion = Result(await hostStore.ReadPlaylistAsync(Library, original.PlaylistId, token))!;
                Assert.Equal(2L, hostVersion.Revision);
                Assert.Equal(reordered.Select(entry => entry.EntryId), hostVersion.Entries.Select(entry => entry.EntryId));
                var published = DesktopAccepted(await remote.ReadAsync(original.PlaylistId, token));
                Assert.Equal(reordered, published.Entries.ToArray());
                Assert.Equal(published.Entries.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)),
                    restored.Queue.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)));
                VerifyRestoredRecordingChoices(restored, new(selectedBinding.LibraryId, selectedBinding.LocalCatalogId));
                Assert.Equal("Reviewed locally", DesktopAccepted(await remote.ReadAsync(committed.Playlists[0].Version.PlaylistId, token)).Name);
                Assert.Equal((0, 0, 0), (source.Writes, author.Writes, recipient.Writes));
            }
            VerifyRegisteredRetainedPlaylistTargets(authorFiles.Store, initialDraft, original, withheld.Delivery.Author, selectedBinding, selectedKeys,
                session, queueOperation);
            Assert.Equal(files.Originals, SourceFingerprints(files.Locations));

            CommandContext Command() => new(context, Guid.NewGuid());
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Starts from the persisted queue and checks album precedence over the preferred recording.</summary>
    /// <remarks>2026-12-31: Bind the registered publication and checkpoint path to two eligible same-mode choices for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    private static void VerifyRestoredRecordingChoices(PlaybackCheckpoint restored, RecordingCatalogScope scope)
    {
        var original = new RecordingVersionCandidate(scope, StableItem, StableAlbum, "original.flac",
            RecordingClassification.Studio, true);
        var albumMatch = new RecordingVersionCandidate(scope, Guid.NewGuid(), StableAlbum, "album-concert.flac",
            RecordingClassification.LivePerformance, true);
        var preferred = new RecordingVersionCandidate(scope, Guid.NewGuid(), Guid.NewGuid(), "preferred-concert.flac",
            RecordingClassification.LivePerformance, true);
        Assert.Collection(restored.Queue,
            entry => Verify(entry, null, preferred, "saved-preference"),
            entry => Verify(entry, StableAlbum, albumMatch, "album-context"));

        void Verify(QueueEntry occurrence, Guid? context, RecordingVersionCandidate expected, string reason)
        {
            Assert.Equal(StableItem, occurrence.TrackId);
            Assert.Equal(context, occurrence.AlbumContextId);
            var result = RecordingVersionResolver.Resolve(new(scope, occurrence, RecordingSelectionMode.Concert,
                true, original, [preferred, albumMatch], preferred.TrackId, null));
            Assert.Equal((RecordingVersionDisposition.Play, reason), (result.Disposition, result.Reason));
            Assert.Equal(expected, result.File);
            Assert.Equal(occurrence, result.Occurrence);
        }
    }

    private static async Task<(RequestDispatcher Routes, RegisteredNativeEditAuthority Authority, RegisteredNativeCatalogPlaylists Owner)>
        OpenRegisteredPlaylistRoutes(LiteDbDesktopPlaylistStore desktop, Guid instance, Guid session, RegisteredMetadataOwner worker, CancellationToken token)
    {
        var authority = DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, instance, token))!;
        var binding = authority.Binding;
        var scope = new LibraryBatchScope(Library, instance);
        var catalog = new LiteDbCatalogReader(desktop, Library, binding.MusicRoot, () => true, batchScope: scope);
        catalog.ActivateNativeCatalog(new(binding, new LocalCatalogMedia(binding.MusicRoot), [], [], [],
            new Dictionary<Guid, NativeTrackRatingTarget>(), []), authority.Access.Enrollment.AgreementId, authority.Access.SnapshotId);
        var legacy = new LegacyPlaylistsDenied();
        var owner = new RegisteredNativeCatalogPlaylists(desktop, Library, instance, legacy, legacy,
            selection => catalog.UsesNativeSelection(selection.LocalCatalogId, selection.AgreementId, selection.SnapshotId));
        var fallback = new MetadataLegacyDenied();
        var batches = new LibraryBatchHandlers(scope, desktop, fallback, nativePublisher: new NativeLocalBatchPublisher(desktop, worker, fallback));
        var builder = new RequestDispatcher.Builder();
        batches.Register(builder);
        new PlaylistWorkspaceHandlers(owner, owner, owner, owner, instance, batches).Register(builder);
        new PlaybackSessionHandlers(new(session, 0, new(0, [], true), PlaybackCapabilities.Transport, TransportStatus.Stopped),
            DeckId.A, new PlaylistAudioNotUsed(), owner, queuePlaylists: new(owner, owner, owner, instance, batches)).Register(builder);
        return (builder.Build(), authority, owner);
    }

    private sealed class LegacyPlaylistsDenied : IPlaylistPublicationHost, IPublishedPlaylistReader
    {
        public Task<Outcome<PlaylistSavedReceipt>> SaveAsync(PendingPlaylistSave operation, RequestContext request, CancellationToken token) =>
            throw new InvalidOperationException("An active native playlist attempted the legacy Host writer.");
        public Task<Outcome<PublishedPlaylist>> ReadAsync(Guid playlistId, CancellationToken token) =>
            throw new InvalidOperationException("An active native playlist attempted the legacy projection.");
    }

    private sealed class PlaylistAudioNotUsed : IPlaybackSeekTarget
    {
        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken token) =>
            throw new InvalidOperationException("Editing a playlist queue must not seek audio.");
    }

    private sealed class LoseFirstRegisteredPlaylistReply(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private bool lost;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (!lost && response.IsSuccessStatusCode && request.RequestUri?.AbsolutePath.EndsWith("/native-replica-edits/playlists", StringComparison.Ordinal) == true)
            {
                lost = true;
                response.Dispose();
                throw new HttpRequestException("Fixture interrupted the successful playlist submission response.");
            }
            return response;
        }
    }
}
