using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Resolves one complete playlist and favorite commit or preserves the newer author edition over authenticated TLS.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation binds the exact pinned ListenerOperationsReplayAtTheirOwnAtomicBoundary case.</remarks>
    [Theory]
    [InlineData(DirectNativeMetadataChoice.KeepPeer, false)]
    [InlineData(DirectNativeMetadataChoice.KeepLocal, false)]
    [InlineData(DirectNativeMetadataChoice.KeepLocal, true)]
    public async Task NativeAppRecordResolutionVerifiesWholeGroupBeforeOriginalOrReplacementProgress(DirectNativeMetadataChoice choice, bool authorChanged)
    {
        using var sourceCertificate = CreateCertificate();
        using var receiverCertificate = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("beets-app-record-resolution-");
        try
        {
            var actor = new MediaStoreFixture(directory, new(Guid.NewGuid(), Key(sourceCertificate)), new(Guid.NewGuid(), Key(receiverCertificate)));
            var directions = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, directions, directions);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target, [.. Enumerable.Repeat((byte)1, 32)],
                [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(2));
            var digest = DirectPeerAgreementProof.GetTermsDigest(transcript);
            var fixture = new NativeBaselineTransportFixture(new string('A', 64));
            var origin = Guid.NewGuid();
            var recipientTarget = new DirectPeerCatalogTarget(actor.Agreement, actor.TargetCatalog);
            var recipientContext = new RequestContext(Guid.NewGuid(), origin) { DirectCatalog = recipientTarget };
            using var source = actor.OpenSource();
            using var recipient = actor.OpenTarget();
            var endpoints = new MediaEndpoints(sourceCertificate, receiverCertificate, new(source, TimeProvider.System), new(recipient, TimeProvider.System),
                actor.Source, actor.Target);
            await PrepareOwnedMediaBaselineAsync(actor, source, recipient, endpoints, transcript,
                Sign(sourceCertificate, actor.Source.InstanceId, digest, DirectPeerProofKind.Approve),
                Sign(receiverCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Approve), token);
            var sourceBinding = Assert.IsType<NativeLibraryBinding>(GroupSuccess(await ((INativeLibraryBindingStore)source).ReadNativeLibraryBindingAsync(source.StoreId, token)));
            var keys = GroupSuccess(await ((INativeLibraryBindingStore)source).ReadNativeEntityKeysAsync(actor.Library, sourceBinding.LocalCatalogId, token));
            var receiverKeys = GroupSuccess(await ((INativeLibraryBindingStore)recipient).ReadNativeEntityKeysAsync(actor.Library, actor.TargetCatalog, token));
            var receiverWorker = await InspectEnrolledReceiverAsync(fixture, sourceBinding, keys, receiverKeys, actor.TargetRoot, token);
            var item = keys.First(key => key.EntityKind == NativeEntityKind.Item).StableEntityId;
            var album = keys.First(key => key.EntityKind == NativeEntityKind.Album).StableEntityId;
            var sourceContext = new RequestContext(Guid.NewGuid(), origin) { DirectCatalog = new(actor.Agreement, sourceBinding.LocalCatalogId) };
            var sourceDispatcher = new DirectPeerCatalogDispatcher(new RequestDispatcher.Builder().Build(), source, origin, actor.SourceRoot, new(source, fixture));
            var appRoutes = new RequestDispatcher.Builder();
            var identities = new DirectPeerIdentityService(recipient.StoreId, recipient, new AppRecordNoSigningKey(), TimeProvider.System);
            new DesktopDirectNativeConflictRoutes(origin, identities, new(recipient), new(new DirectNativeMetadataKeepPeer(recipient, receiverWorker)), appRecords: recipient)
                .Register(appRoutes);
            var receiverDispatcher = new DirectPeerCatalogDispatcher(appRoutes.Build(), recipient, origin, actor.TargetRoot, new(recipient, receiverWorker));
            var scope = Assert.Single(GroupSuccess(await new DirectNativeMetadataReconciler(source, fixture).ReadPendingScopesAsync(actor.Source, token))).Outbound;

            GroupSuccess(await sourceDispatcher.SendAsync(new SetLibraryBatchMode(true, 0), GroupCommand(sourceContext), token));
            foreach (var title in new[] { "First baseline", "Second baseline" })
            {
                var capture = new PlaylistDraftSource.QueueSnapshot(source.StoreId, 1, [item, item]) { AlbumContexts = [album, null] };
                var draft = GroupSuccess(await sourceDispatcher.SendAsync(new CreatePlaylistDraft(capture), GroupCommand(sourceContext), token));
                GroupSuccess(await sourceDispatcher.SendAsync(new SavePlaylist(draft.DraftId, title, draft.Revision, null), GroupCommand(sourceContext), token));
            }
            await CommitNativeAppTestBatchAsync(sourceDispatcher, sourceContext, token);
            var baseline = Assert.IsType<DirectNativePlaylistFrame>(GroupSuccess(await source.ReadNextNativePlaylistFrameAsync(new(scope, 0, null), actor.Source,
                actor.Target, token)));
            var inherited = Assert.IsType<DirectNativePlaylistAck>(GroupSuccess(await recipient.ApplyNativePlaylistFrameAsync(baseline,
                actor.Target, actor.Source, token)).Acknowledgment);
            Assert.True(GroupSuccess(await source.AcknowledgeNativePlaylistFrameAsync(inherited, actor.Source, actor.Target, token)));
            var competingId = baseline.Editions[1].Playlist.Version.PlaylistId;
            await EditNativeAppTestPlaylistAsync(receiverDispatcher, recipientContext, competingId, "Local version two", token);
            await EditNativeAppTestPlaylistAsync(receiverDispatcher, recipientContext, competingId, "Local version three", token);
            foreach (var edition in baseline.Editions)
                await EditNativeAppTestPlaylistAsync(sourceDispatcher, sourceContext, edition.Playlist.Version.PlaylistId, "Peer " + edition.Playlist.Name, token);
            var additional = GroupSuccess(await sourceDispatcher.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.Empty()), GroupCommand(sourceContext), token));
            GroupSuccess(await sourceDispatcher.SendAsync(new SavePlaylist(additional.DraftId, "Peer new playlist", additional.Revision, null),
                GroupCommand(sourceContext), token));
            var favorite = GroupSuccess(await sourceDispatcher.QueryAsync(new GetFavorite(item), sourceContext, token));
            GroupSuccess(await sourceDispatcher.SendAsync(new SetFavorite(item, true, favorite.Revision), GroupCommand(sourceContext), token));
            await CommitNativeAppTestBatchAsync(sourceDispatcher, sourceContext, token);
            var original = Assert.IsType<DirectNativePlaylistFrame>(GroupSuccess(await source.ReadNextNativePlaylistFrameAsync(new(scope,
                inherited.CatalogRevision, null), actor.Source, actor.Target, token)));
            Assert.Equal(3, original.Editions.Length);
            Assert.Single(original.Records!);
            var newPlaylist = Assert.Single(original.Editions, edition => edition.Playlist.Name == "Peer new playlist").Playlist.Version.PlaylistId;
            var held = GroupSuccess(await recipient.ApplyNativePlaylistFrameAsync(original, actor.Target, actor.Source, token));
            Assert.Equal(competingId, held.CompetingPlaylistId);
            Assert.Null(held.Acknowledgment);
            Assert.False(GroupSuccess(await receiverDispatcher.QueryAsync(new GetFavorite(item), recipientContext, token)).IsFavorite);
            var query = new GetDirectNativeAppRecordConflicts(recipientTarget);
            var conflict = Assert.Single(GroupSuccess(await receiverDispatcher.QueryAsync(query, recipientContext, token)));
            Assert.Equal(4, conflict.Local.Length);
            Assert.Equal(4, conflict.Peer.Length);
            Assert.Null(conflict.Local.Single(record => record.RecordId == newPlaylist).Playlist);
            Assert.Equal("Local version three", conflict.Local.Single(record => record.RecordId == competingId).Playlist?.Name);
            var command = new ResolveDirectNativeAppRecordConflict(recipientTarget, conflict.Token, choice);
            Assert.IsType<Outcome<DirectNativeAppRecordResolutionReceipt>.Conflict>(await receiverDispatcher.SendAsync(command with
            { Expected = conflict.Token with { LocalGroupSha256 = new string('E', 64) } }, GroupCommand(recipientContext), token));
            var attempt = GroupCommand(recipientContext);
            var admitted = GroupSuccess(await receiverDispatcher.SendAsync(command, attempt, token));
            Assert.Equal(admitted, GroupSuccess(await receiverDispatcher.SendAsync(command, attempt, token)));

            if (choice == DirectNativeMetadataChoice.KeepPeer)
            {
                Assert.Equal(DirectNativeAppRecordResolutionState.PeerApplied, admitted.State);
                var progress = GroupSuccess(await recipient.ReadNativePlaylistProgressAsync(scope, actor.Target, actor.Source, token));
                Assert.Equal(original.CatalogRevision, progress.ThroughRevision);
                Assert.Null(progress.LatestSupersession);
                Assert.True(GroupSuccess(await source.AcknowledgeNativePlaylistFrameAsync(progress.LatestAcknowledgment!, actor.Source, actor.Target, token)));
                Assert.Equal(4, GroupSuccess(await receiverDispatcher.QueryAsync(new GetPublishedPlaylist(competingId), recipientContext, token)).Version.Revision);
                Assert.Equal("Peer new playlist", GroupSuccess(await receiverDispatcher.QueryAsync(new GetPublishedPlaylist(newPlaylist), recipientContext, token)).Name);
                Assert.True(GroupSuccess(await receiverDispatcher.QueryAsync(new GetFavorite(item), recipientContext, token)).IsFavorite);
                Assert.Empty(GroupSuccess(await receiverDispatcher.QueryAsync(query, recipientContext, token)));
                await EditNativeAppTestPlaylistAsync(sourceDispatcher, sourceContext, competingId, "Peer successor", token);
                await CommitNativeAppTestBatchAsync(sourceDispatcher, sourceContext, token);
                var successor = Assert.IsType<DirectNativePlaylistFrame>(GroupSuccess(await source.ReadNextNativePlaylistFrameAsync(new(scope,
                    progress.ThroughRevision, null), actor.Source, actor.Target, token)));
                Assert.NotNull(GroupSuccess(await recipient.ApplyNativePlaylistFrameAsync(successor, actor.Target, actor.Source, token)).Acknowledgment);
                Assert.Equal(5, GroupSuccess(await receiverDispatcher.QueryAsync(new GetPublishedPlaylist(competingId), recipientContext, token)).Version.Revision);
                return;
            }

            Assert.Equal(DirectNativeAppRecordResolutionState.AwaitingAuthor, admitted.State);
            Assert.Equal(DirectNativeConflictReviewState.AwaitingAuthor,
                Assert.Single(GroupSuccess(await receiverDispatcher.QueryAsync(query, recipientContext, token))).ReviewState);
            if (authorChanged)
            {
                await EditNativeAppTestPlaylistAsync(sourceDispatcher, sourceContext, competingId, "Author newer value", token);
                await CommitNativeAppTestBatchAsync(sourceDispatcher, sourceContext, token);
            }
            var offer = Assert.IsType<DirectNativeAppResolutionOffer>(GroupSuccess(await recipient.ReadPendingDirectNativeAppResolutionAsync(scope,
                actor.Target, actor.Source, token)));
            await WithPairAsync(sourceCertificate, receiverCertificate, Key(receiverCertificate), Key(sourceCertificate), async (server, client, wire) =>
            {
                var authorSession = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, actor.Source, actor.Target, wire);
                var recipientSession = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, actor.Target, actor.Source, wire);
                await Task.WhenAll(authorSession, recipientSession);
                var request = (await recipientSession).OfferNativeAppResolutionAsync(offer, recipient, wire, token);
                var first = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                Assert.Equal(DirectPeerControlKind.NativeAppResolutionOfferHeader, first.Kind);
                await Task.WhenAll(request, (await authorSession).ServeNativeAppResolutionAsync(first, source, wire));
                return true;
            }, token);
            var taken = GroupSuccess(await recipient.ReadNativePlaylistProgressAsync(scope, actor.Target, actor.Source, token));
            var current = GroupSuccess(await sourceDispatcher.QueryAsync(new GetPublishedPlaylist(competingId), sourceContext, token));
            var result = GroupSuccess(await source.ConfirmDirectNativeAppResolutionAsAuthorAsync(offer, actor.Source, actor.Target, token));
            Assert.True(GroupSuccess(await recipient.CompleteDirectNativeAppResolutionAsync(offer, result, actor.Target, actor.Source, token)));
            if (authorChanged)
            {
                Assert.Equal("Author newer value", current.Name);
                Assert.Equal(inherited.CatalogRevision, taken.ThroughRevision);
                Assert.Equal(inherited, taken.LatestAcknowledgment);
                Assert.Null(taken.LatestSupersession);
                var competing = Assert.Single(GroupSuccess(await receiverDispatcher.QueryAsync(query, recipientContext, token)));
                Assert.Equal("Author newer value", competing.AuthorCompetition.Single(record => record.RecordId == competingId).Playlist?.Name);
                Assert.Equal(DirectNativeConflictReviewState.AuthorCompeting, competing.ReviewState);
                Assert.Equal(DirectNativeAppResolutionJson.Digest(result), competing.Token.AuthorCompetitionSha256);
                Assert.IsType<Outcome<DirectNativeAppRecordResolutionReceipt>.Conflict>(await receiverDispatcher.SendAsync(
                    command with { Choice = DirectNativeMetadataChoice.KeepPeer }, GroupCommand(recipientContext), token));
                var followup = GroupSuccess(await receiverDispatcher.SendAsync(
                    new ResolveDirectNativeAppRecordConflict(recipientTarget, competing.Token, DirectNativeMetadataChoice.KeepPeer),
                    GroupCommand(recipientContext), token));
                Assert.Equal(DirectNativeAppRecordResolutionState.PeerApplied, followup.State);
                var originalAccepted = GroupSuccess(await recipient.ReadNativePlaylistProgressAsync(scope, actor.Target, actor.Source, token));
                Assert.Equal(original.CatalogRevision, originalAccepted.ThroughRevision);
                Assert.True(GroupSuccess(await source.AcknowledgeNativePlaylistFrameAsync(originalAccepted.LatestAcknowledgment!, actor.Source, actor.Target, token)));
                var successor = Assert.IsType<DirectNativePlaylistFrame>(GroupSuccess(await source.ReadNextNativePlaylistFrameAsync(
                    new(scope, originalAccepted.ThroughRevision, null), actor.Source, actor.Target, token)));
                Assert.NotNull(GroupSuccess(await recipient.ApplyNativePlaylistFrameAsync(successor, actor.Target, actor.Source, token)).Acknowledgment);
                Assert.Equal("Author newer value", GroupSuccess(await receiverDispatcher.QueryAsync(new GetPublishedPlaylist(competingId), recipientContext, token)).Name);
                return;
            }
            Assert.Equal("Local version three", current.Name);
            Assert.Equal(DirectNativeAppRecordResolutionState.AuthorSuperseded, result.State);
            Assert.Equal(original.CatalogRevision, taken.ThroughRevision);
            Assert.Null(taken.LatestAcknowledgment);
            Assert.Equal(DirectNativeAppResolutionJson.Confirmation(result), taken.LatestSupersession);
            Assert.Null(GroupSuccess(await source.ReadNextNativePlaylistFrameAsync(new(scope, taken.ThroughRevision, null, taken.LatestSupersession),
                actor.Source, actor.Target, token)));
            Assert.False(GroupSuccess(await sourceDispatcher.QueryAsync(new GetFavorite(item), sourceContext, token)).IsFavorite);
            var absent = Assert.IsType<Outcome<PublishedPlaylist>.Invalid>(await sourceDispatcher.QueryAsync(new GetPublishedPlaylist(newPlaylist), sourceContext, token));
            Assert.Equal("playlist-not-found", Assert.Single(absent.Issues).Code);
            Assert.Empty(GroupSuccess(await receiverDispatcher.QueryAsync(query, recipientContext, token)));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static CommandContext GroupCommand(RequestContext context) => new(context, Guid.NewGuid());

    private static async Task CommitNativeAppTestBatchAsync(IRequestDispatcher dispatcher, RequestContext context, CancellationToken token)
    {
        var reviewed = GroupSuccess(await dispatcher.QueryAsync(new GetLibraryBatchReview(), context, token));
        GroupSuccess(await dispatcher.SendAsync(new CommitLibraryBatch(new(reviewed.Version, reviewed.ReviewId!.Value)), GroupCommand(context), token));
    }

    private static async Task EditNativeAppTestPlaylistAsync(IRequestDispatcher dispatcher, RequestContext context, Guid playlist, string name,
        CancellationToken token)
    {
        var current = GroupSuccess(await dispatcher.QueryAsync(new GetPublishedPlaylist(playlist), context, token));
        var draft = GroupSuccess(await dispatcher.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.SavedPlaylist(playlist, current.Version.Revision)),
            GroupCommand(context), token));
        GroupSuccess(await dispatcher.SendAsync(new SavePlaylist(draft.DraftId, name, draft.Revision, current.Version.Revision), GroupCommand(context), token));
    }

    private static T GroupSuccess<T>(Outcome<T> result)
    {
        var detail = result is Outcome<T>.Invalid invalid ? string.Join(", ", invalid.Issues.Select(issue => issue.Code)) : result.ToString();
        Assert.True(result is Outcome<T>.Success, detail);
        return Assert.IsType<Outcome<T>.Success>(result).Value;
    }

    private static async Task<INativeLibraryWorker> InspectEnrolledReceiverAsync(INativeLibraryWorker sourceWorker, NativeLibraryBinding source,
        IReadOnlyList<NativeEntityKey> sourceKeys, IReadOnlyList<NativeEntityKey> receiverKeys, string receiverRoot, CancellationToken token)
    {
        var read = await sourceWorker.ExecuteAsync(new(NativeWorkerOperation.Inspect, new(source.ConfigPath, source.CatalogPath, source.MusicRoot)), token);
        var sourceInspection = Assert.IsType<NativeCatalogInspection>(read.Inspection);
        return new AppRecordReceiverInspection(sourceInspection with
        {
            Options = sourceInspection.Options with { MusicRoot = receiverRoot },
            Albums = [.. sourceInspection.Albums.Select(ReceiverRecord)],
            Items = [.. sourceInspection.Items.Select(ReceiverRecord)]
        });

        NativeEntityRecord ReceiverRecord(NativeEntityRecord record)
        {
            var key = ReceiverKey(record.Kind, record.NativeKey);
            return record with
            {
                NativeKey = key.NativeKey,
                IdentityDigest = key.NativeIdentityDigest,
                AlbumNativeKey = record.AlbumNativeKey is { } albumKey ? ReceiverKey(NativeEntityKind.Album, albumKey).NativeKey : null
            };
        }

        NativeEntityKey ReceiverKey(NativeEntityKind kind, long nativeKey)
        {
            var sourceKey = Assert.Single(sourceKeys, key => key.EntityKind == kind && key.NativeKey == nativeKey);
            return Assert.Single(receiverKeys, key => key.EntityKind == kind && key.StableEntityId == sourceKey.StableEntityId);
        }
    }

    private sealed class AppRecordReceiverInspection(NativeCatalogInspection expected) : INativeLibraryWorker
    {
        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            Assert.Equal(NativeWorkerOperation.Inspect, request.Operation);
            Assert.Equal(expected.Options.MusicRoot, request.Locations.MusicRoot);
            return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Inspection: expected));
        }
    }

    private sealed class AppRecordNoSigningKey : IDirectPeerKeyVault
    {
        public Task<ECDsa?> OpenAsync(string keyReference, bool canCreate, CancellationToken token) =>
            throw new InvalidOperationException("The approved app-owned conflict must use the remembered Direct identity.");
    }
}
