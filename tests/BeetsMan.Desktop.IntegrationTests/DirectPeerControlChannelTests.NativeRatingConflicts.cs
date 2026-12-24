using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Resolves one held rating over the exact Direct owner and preserves subsequent unrelated positions.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and FR-LIBRARY-003#ac-track-rating preserve an absent rating independently of an accepted clear.</remarks>
    [Theory]
    [InlineData(DirectNativeMetadataChoice.KeepPeer, false, false)]
    [InlineData(DirectNativeMetadataChoice.KeepLocal, false, false)]
    [InlineData(DirectNativeMetadataChoice.KeepLocal, true, false)]
    [InlineData(DirectNativeMetadataChoice.KeepLocal, false, true)]
    public async Task DirectNativeRatingChoicesVerifyAnExactOwnerAndOnlyTheirOriginalSlot(DirectNativeMetadataChoice choice, bool authorChanged, bool absent)
    {
        using var sourceCertificate = CreateCertificate();
        using var receiverCertificate = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("beets-direct-rating-conflict-");
        try
        {
            var actor = new MediaStoreFixture(directory, new(Guid.NewGuid(), Key(sourceCertificate)), new(Guid.NewGuid(), Key(receiverCertificate)));
            var directions = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, directions, directions);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target, [.. Enumerable.Repeat((byte)1, 32)],
                [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(2));
            var digest = DirectPeerAgreementProof.GetTermsDigest(transcript);
            var sourceApproval = Sign(sourceCertificate, actor.Source.InstanceId, digest, DirectPeerProofKind.Approve);
            var receiverApproval = Sign(receiverCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Approve);
            var fixture = new NativeBaselineTransportFixture(new string('A', 64));
            using var source = actor.OpenSource();
            using var receiver = actor.OpenTarget();
            var endpoints = new MediaEndpoints(sourceCertificate, receiverCertificate, new(source, TimeProvider.System), new(receiver, TimeProvider.System),
                actor.Source, actor.Target);
            await PrepareOwnedMediaBaselineAsync(actor, source, receiver, endpoints, transcript, sourceApproval, receiverApproval, token);
            var scope = Assert.Single(GroupSuccess(await new DirectNativeMetadataReconciler(source, fixture).ReadPendingScopesAsync(actor.Source, token))).Outbound;
            var sourceBindings = (INativeLibraryBindingStore)source;
            var binding = Assert.IsType<NativeLibraryBinding>(GroupSuccess(await sourceBindings.ReadNativeLibraryBindingAsync(source.StoreId, token)));
            var sourceKeys = GroupSuccess(await sourceBindings.ReadNativeEntityKeysAsync(actor.Library, binding.LocalCatalogId, token));
            var tracks = sourceKeys.Where(key => key.EntityKind == NativeEntityKind.Item).OrderBy(key => key.NativeKey).ToArray();
            Assert.Equal(2, tracks.Length);
            var first = ToRatingTarget(tracks[0]);
            var other = ToRatingTarget(tracks[1]);
            var receivedFirst = ToRatingTarget(Assert.IsType<NativeEntityKey>(GroupSuccess(await ((INativeLibraryBindingStore)receiver)
                .ReadNativeEntityKeyAsync(actor.Library, actor.TargetCatalog, NativeEntityKind.Item, first.StableTrackId, token))));
            var receivedOther = ToRatingTarget(Assert.IsType<NativeEntityKey>(GroupSuccess(await ((INativeLibraryBindingStore)receiver)
                .ReadNativeEntityKeyAsync(actor.Library, actor.TargetCatalog, NativeEntityKind.Item, other.StableTrackId, token))));

            // Seed the independently accepted owner states before any new peer delivery, including an explicit clear.
            if (absent)
                await SeedRatingConflictOwnerAsync(source, first, actor.Source.InstanceId, 2, token);
            else
                await SeedRatingConflictOwnerAsync(receiver, receivedFirst, actor.Target.InstanceId, null, token);
            var preserved = await ReadAcceptedAsync(receiver, receivedFirst, token);
            Assert.Equal(absent, preserved.Accepted is null);
            Assert.Null(preserved.Accepted?.Rating);

            var app = Guid.NewGuid();
            var sourceContext = new RequestContext(Guid.NewGuid(), app) { DirectCatalog = new(actor.Agreement, binding.LocalCatalogId) };
            var selected = new DirectPeerCatalogTarget(actor.Agreement, actor.TargetCatalog);
            var receiverContext = new RequestContext(Guid.NewGuid(), app) { DirectCatalog = selected };
            var sourceApp = new DirectPeerCatalogDispatcher(new RequestDispatcher.Builder().Build(), source, app, actor.SourceRoot, new(source, fixture));
            var routes = new RequestDispatcher.Builder();
            var identities = new DirectPeerIdentityService(receiver.StoreId, receiver, new AppRecordNoSigningKey(), TimeProvider.System);
            var receiverKeys = GroupSuccess(await ((INativeLibraryBindingStore)receiver).ReadNativeEntityKeysAsync(actor.Library, actor.TargetCatalog, token));
            var receiverWorker = await InspectEnrolledReceiverAsync(fixture, binding, sourceKeys, receiverKeys, actor.TargetRoot, token);
            var ratingViews = new DirectNativeCatalogViews(receiver, receiverWorker);
            new DesktopDirectNativeConflictRoutes(app, identities, new(receiver), new(new DirectNativeMetadataKeepPeer(receiver, receiverWorker)),
                appRecords: receiver, catalogViews: ratingViews).Register(routes);
            var receiverApp = new DirectPeerCatalogDispatcher(routes.Build(), receiver, app, actor.TargetRoot);
            await SaveRatingAsync(first.StableTrackId, 4);
            await SaveRatingAsync(other.StableTrackId, 3);
            var original = Assert.IsType<NativeRatingDelivery>(GroupSuccess(await source.ReadNextDirectNativeRatingAsync(scope, 0, actor.Source, actor.Target, token)));
            Assert.Equal((first.StableTrackId, 1L), (original.StableTrackId, original.Position));
            Assert.IsType<Outcome<DirectNativeRatingAck>.Conflict>(await receiver.ApplyDirectNativeRatingAsync(scope, original, actor.Target, actor.Source, token));
            Assert.Equal(preserved, await ReadAcceptedAsync(receiver, receivedFirst, token));
            Assert.IsType<Outcome<NativeRatingDelivery?>.Conflict>(await source.ReadNextDirectNativeRatingAsync(scope, 2, actor.Source, actor.Target, token));
            var query = new GetDirectNativeRatingConflicts(selected);
            var conflict = Assert.Single(GroupSuccess(await receiverApp.QueryAsync(query, receiverContext, token)));
            Assert.Null(conflict.TrackTitle);
            var selectedNative = Assert.IsType<SelectedDirectNativeCatalog>(GroupSuccess(await receiver.ReadDirectNativeCatalogAsync(selected, false, token)));
            GroupSuccess(await ratingViews.OpenAsync(selected, selectedNative, false, token));
            var named = Assert.Single(GroupSuccess(await receiverApp.QueryAsync(query, receiverContext, token)));
            Assert.Equal("Shared album track", named.TrackTitle);
            Assert.Equal(conflict.Token, named.Token);
            Assert.Null(ratingViews.ReadNativeConflictTrackTitle(named.Token with { Scope = named.Token.Scope with { BaselineSnapshotId = Guid.NewGuid() } }));
            Assert.Equal(preserved.Accepted, conflict.ObservedWhenHeld);
            Assert.Equal(preserved.Accepted, conflict.Token.Local.Accepted);
            Assert.Equal(original.Accepted, conflict.Incoming);
            var command = new ResolveDirectNativeRatingConflict(selected, conflict.Token, choice);
            var stale = command with { Expected = conflict.Token with { Local = conflict.Token.Local with { ItemRevision = conflict.Token.Local.ItemRevision + 1 } } };
            Assert.IsType<Outcome<DirectNativeRatingResolutionReceipt>.Conflict>(await receiverApp.SendAsync(stale, GroupCommand(receiverContext), token));
            var attempt = GroupCommand(receiverContext);
            var admission = GroupSuccess(await receiverApp.SendAsync(command, attempt, token));
            Assert.Equal(admission, GroupSuccess(await receiverApp.SendAsync(command, attempt, token)));
            if (choice == DirectNativeMetadataChoice.KeepLocal)
            {
                Assert.Equal(DirectNativeRatingResolutionState.AwaitingAuthor, admission.State);
                Assert.Equal(new DirectNativeRatingProgress(0, null), GroupSuccess(await receiver.ReadDirectNativeRatingProgressAsync(scope, actor.Target, actor.Source, token)));
                if (authorChanged)
                    await SaveRatingAsync(first.StableTrackId, 5);
                var offer = Assert.IsType<DirectNativeRatingResolutionOffer>(GroupSuccess(await receiver.ReadPendingDirectNativeRatingResolutionAsync(
                    scope, actor.Target, actor.Source, token)));
                await WithPairAsync(sourceCertificate, receiverCertificate, Key(receiverCertificate), Key(sourceCertificate), async (server, client, wire) =>
                {
                    var sourceSession = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, actor.Source, actor.Target, wire);
                    var recipientSession = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, actor.Target, actor.Source, wire);
                    await Task.WhenAll(sourceSession, recipientSession);
                    var settling = (await recipientSession).OfferNativeRatingResolutionAsync(offer, receiver, wire, token);
                    var request = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                    Assert.Equal(DirectPeerControlKind.NativeRatingResolutionOffer, request.Kind);
                    await Task.WhenAll(settling, (await sourceSession).ServeNativeRatingResolutionAsync(request, source, wire));
                    return true;
                }, token);
                var result = GroupSuccess(await source.ConfirmDirectNativeRatingResolutionAsAuthorAsync(offer, actor.Source, actor.Target, token));
                Assert.True(GroupSuccess(await receiver.CompleteDirectNativeRatingResolutionAsync(offer, result, actor.Target, actor.Source, token)));
                if (authorChanged)
                {
                    Assert.Equal(5, (await ReadAcceptedAsync(source, first, token)).Accepted?.Rating);
                    Assert.Equal(new DirectNativeRatingProgress(0, null), GroupSuccess(await receiver.ReadDirectNativeRatingProgressAsync(scope, actor.Target, actor.Source, token)));
                    var newer = Assert.Single(GroupSuccess(await receiverApp.QueryAsync(query, receiverContext, token)));
                    Assert.Equal(DirectNativeConflictReviewState.AuthorCompeting, newer.ReviewState);
                    Assert.Equal(5, newer.AuthorCompetition?.Accepted?.Rating);
                    Assert.Equal(DirectNativeRatingResolutionJson.Digest(result), newer.Token.AuthorCompetitionDigest);
                    Assert.IsType<Outcome<DirectNativeRatingResolutionReceipt>.Conflict>(await receiverApp.SendAsync(
                        command with { Choice = DirectNativeMetadataChoice.KeepPeer }, GroupCommand(receiverContext), token));
                    var newerChoice = GroupSuccess(await receiverApp.SendAsync(new ResolveDirectNativeRatingConflict(selected, newer.Token,
                        DirectNativeMetadataChoice.KeepPeer), GroupCommand(receiverContext), token));
                    Assert.Equal(DirectNativeRatingResolutionState.PeerApplied, newerChoice.State);
                }
                else
                {
                    Assert.Equal(DirectNativeRatingResolutionState.AuthorSuperseded, result.State);
                    Assert.Equal(preserved.Accepted, (await ReadAcceptedAsync(source, first, token)).Accepted);
                    Assert.Equal(preserved, await ReadAcceptedAsync(receiver, receivedFirst, token));
                }
            }
            else
                Assert.Equal(DirectNativeRatingResolutionState.PeerApplied, admission.State);

            var progress = GroupSuccess(await receiver.ReadDirectNativeRatingProgressAsync(scope, actor.Target, actor.Source, token));
            Assert.Equal(1, progress.ThroughPosition);
            if (choice == DirectNativeMetadataChoice.KeepPeer || authorChanged)
            {
                Assert.Null(progress.LatestSupersession);
                Assert.Equal(original.Operation.OperationId, progress.LatestAcknowledgment?.OperationId);
                Assert.Equal(original.Accepted, (await ReadAcceptedAsync(receiver, receivedFirst, token)).Accepted);
            }
            else
            {
                Assert.Null(progress.LatestAcknowledgment);
                Assert.Equal(original.Operation.OperationId, progress.LatestSupersession?.OriginalOperationId);
                var falseAck = new DirectNativeRatingAck(scope, 1, original.Operation.OperationId, NativeRatingDeliveryProtocol.Digest(original));
                Assert.IsType<Outcome<bool>.Conflict>(await source.AcknowledgeDirectNativeRatingAsync(falseAck, actor.Source, actor.Target, token));
                var alteredProof = progress.LatestSupersession! with { ResultDigest = new string('A', 64) };
                Assert.IsType<Outcome<NativeRatingDelivery?>.Conflict>(await source.ReadNextDirectNativeRatingAsync(scope, 1, actor.Source, actor.Target, token, alteredProof));
            }
            Assert.Empty(GroupSuccess(await receiverApp.QueryAsync(query, receiverContext, token)));
            await PullNativeRatingAsync(source, receiver, endpoints, new(scope, 1, progress.LatestAcknowledgment, progress.LatestSupersession), token);
            var continued = GroupSuccess(await receiver.ReadDirectNativeRatingProgressAsync(scope, actor.Target, actor.Source, token));
            Assert.Equal(2, continued.ThroughPosition);
            Assert.Equal(3, (await ReadAcceptedAsync(receiver, receivedOther, token)).Accepted?.Rating);
            if (authorChanged)
            {
                var successor = Assert.IsType<NativeRatingDelivery>(GroupSuccess(await source.ReadNextDirectNativeRatingAsync(scope, 2, actor.Source, actor.Target, token)));
                Assert.Equal((first.StableTrackId, 3L, (int?)5), (successor.StableTrackId, successor.Position, successor.Accepted.Rating));
            }

            async Task SaveRatingAsync(Guid track, int rating)
            {
                var edition = GroupSuccess(await sourceApp.QueryAsync(new GetTrackRating(track), sourceContext, token));
                GroupSuccess(await sourceApp.SendAsync(new SetTrackRating(track, edition.TrackRevision, rating), GroupCommand(sourceContext), token));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static NativeTrackRatingTarget ToRatingTarget(NativeEntityKey key) =>
        new(key.LibraryId, key.LocalCatalogId, key.StableEntityId, key.NativeKey, key.NativeIdentityDigest);

    private static async Task SeedRatingConflictOwnerAsync(LiteDbDesktopPlaylistStore owner, NativeTrackRatingTarget track, Guid origin,
        int? stars, CancellationToken token)
    {
        var state = await ReadAcceptedAsync(owner, track, token);
        GroupSuccess(await ((INativeTrackRatingStore)owner).SetNativeTrackRatingAsync(new(track, origin, Guid.NewGuid(), state.CurrentTrackRevision, stars), token));
    }
}
