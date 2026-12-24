using System.Text.Json;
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
    /// <summary>Uses pinned reciprocal TLS to recover a lost first receipt and then apply an explicit cleared rating.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating and FR-LIBRARYREPLICA-001#ac-durable-reconciliation retain nullable stars and a separate durable cursor.</remarks>
    [Fact]
    public async Task NativeRatingTlsRecoversLostAcknowledgmentAndClearsExactItem()
    {
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var folder = Directory.CreateTempSubdirectory("beets-native-rating-tls-");
        try
        {
            var actor = new MediaStoreFixture(folder, new(Guid.NewGuid(), Key(sourceCertificate)), new(Guid.NewGuid(), Key(targetCertificate)));
            var both = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, both, both);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target, [.. Enumerable.Repeat((byte)1, 32)],
                [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(2));
            var digest = DirectPeerAgreementProof.GetTermsDigest(transcript);
            var fixture = new NativeBaselineTransportFixture(new string('A', 64));
            DirectNativeEditScope scope;
            NativeTrackRatingTarget targetTrack;
            NativeRatingDelivery original;
            DirectNativeRatingAck exact;
            DirectNativeEditReceiveProgress metadata;
            DirectNativePlaylistProgress playlists;
            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var endpoints = new MediaEndpoints(sourceCertificate, targetCertificate, new(source, TimeProvider.System), new(target, TimeProvider.System),
                    actor.Source, actor.Target);
                await PrepareOwnedMediaBaselineAsync(actor, source, target, endpoints, transcript,
                    Sign(sourceCertificate, actor.Source.InstanceId, digest, DirectPeerProofKind.Approve),
                    Sign(targetCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Approve), token);
                var sourceBindings = (INativeLibraryBindingStore)source;
                var targetBindings = (INativeLibraryBindingStore)target;
                var binding = Assert.IsType<NativeLibraryBinding>(MediaSuccess(await sourceBindings.ReadNativeLibraryBindingAsync(source.StoreId, token)));
                var locations = new NativeLibraryLocations(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot);
                var observed = await fixture.ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token);
                var item = Assert.Single(observed.Inspection!.Items, entry => entry.RelativeAudioPath == "single.flac");
                var sourceKey = Assert.Single(MediaSuccess(await sourceBindings.ReadNativeEntityKeysAsync(actor.Library, binding.LocalCatalogId, token)),
                    row => row.EntityKind == NativeEntityKind.Item && row.NativeKey == item.NativeKey);
                var mapped = Assert.IsType<NativeEntityKey>(MediaSuccess(await targetBindings.ReadNativeEntityKeyAsync(actor.Library, actor.TargetCatalog,
                    NativeEntityKind.Item, sourceKey.StableEntityId, token)));
                Assert.NotEqual(sourceKey.NativeKey, mapped.NativeKey);
                targetTrack = new(actor.Library, actor.TargetCatalog, mapped.StableEntityId, mapped.NativeKey, mapped.NativeIdentityDigest);
                Assert.Null((await ReadAcceptedAsync(target, targetTrack, token)).Accepted);

                var reconciler = new DirectNativeMetadataReconciler(target, fixture);
                scope = Assert.Single(MediaSuccess(await reconciler.ReadPendingScopesAsync(actor.Target, token))).Inbound;
                metadata = MediaSuccess(await reconciler.ReadInboundProgressAsync(scope, actor.Target, actor.Source, token));
                playlists = MediaSuccess(await target.ReadNativePlaylistProgressAsync(scope, actor.Target, actor.Source, token));
                Assert.Equal(new DirectNativeRatingProgress(0, null),
                    MediaSuccess(await target.ReadDirectNativeRatingProgressAsync(scope, actor.Target, actor.Source, token)));

                var origin = Guid.NewGuid();
                var context = new RequestContext(Guid.NewGuid(), origin) { DirectCatalog = new(actor.Agreement, binding.LocalCatalogId) };
                var dispatcher = new DirectPeerCatalogDispatcher(new RequestDispatcher.Builder().Build(), source, origin, binding.MusicRoot, new(source, fixture));
                var initial = MediaSuccess(await dispatcher.QueryAsync(new GetTrackRating(sourceKey.StableEntityId), context, token));
                var set = MediaSuccess(await dispatcher.SendAsync(new SetTrackRating(sourceKey.StableEntityId, initial.TrackRevision, 4),
                    new(context, Guid.NewGuid()), token));
                MediaSuccess(await dispatcher.SendAsync(new SetTrackRating(sourceKey.StableEntityId, set.TrackRevision, null),
                    new(context, Guid.NewGuid()), token));

                (original, exact) = await DropNativeRatingAckAsync(source, target, endpoints, scope, token);
                Assert.Null(original.Before);
                Assert.Equal(4, original.Accepted.Rating);
                Assert.Equal(1, original.Position);
                Assert.Equal(4, (await ReadAcceptedAsync(target, targetTrack, token)).Accepted?.Rating);
            }

            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var endpoints = new MediaEndpoints(sourceCertificate, targetCertificate, new(source, TimeProvider.System), new(target, TimeProvider.System),
                    actor.Source, actor.Target);
                var progress = MediaSuccess(await target.ReadDirectNativeRatingProgressAsync(scope, actor.Target, actor.Source, token));
                Assert.Equal(new DirectNativeRatingProgress(1, exact), progress);
                var wrongDigest = exact with { DeliveryDigest = new string('F', 64) };
                await RejectNativeRatingPollAsync(source, endpoints, new(scope, 1, wrongDigest), token);
                Assert.Equal(original, MediaSuccess(await source.ReadNextDirectNativeRatingAsync(scope, 0, actor.Source, actor.Target, token)));

                await PullNativeRatingAsync(source, target, endpoints, new(scope, progress.ThroughPosition, progress.LatestAcknowledgment), token);
                var clear = Assert.IsType<NativeAcceptedTrackRating>((await ReadAcceptedAsync(target, targetTrack, token)).Accepted);
                Assert.Null(clear.Rating);
                var settled = MediaSuccess(await target.ReadDirectNativeRatingProgressAsync(scope, actor.Target, actor.Source, token));
                Assert.Equal(2, settled.ThroughPosition);
                Assert.NotEqual(original.Operation.OperationId, settled.LatestAcknowledgment?.OperationId);
                Assert.Null(MediaSuccess(await source.ReadNextDirectNativeRatingAsync(scope, 2, actor.Source, actor.Target, token)));
                await PullNativeRatingAsync(source, target, endpoints, new(scope, settled.ThroughPosition, settled.LatestAcknowledgment), token);
                Assert.Equal(settled, MediaSuccess(await target.ReadDirectNativeRatingProgressAsync(scope, actor.Target, actor.Source, token)));
                Assert.Equal(clear, (await ReadAcceptedAsync(target, targetTrack, token)).Accepted);
                Assert.Equal(metadata, MediaSuccess(await new DirectNativeMetadataReconciler(target, fixture)
                    .ReadInboundProgressAsync(scope, actor.Target, actor.Source, token)));
                Assert.Equal(playlists, MediaSuccess(await target.ReadNativePlaylistProgressAsync(scope, actor.Target, actor.Source, token)));

                var revoked = Sign(targetCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Revoke);
                foreach (var journal in new[] { endpoints.SenderJournal, endpoints.ReceiverJournal })
                    Assert.False(VerifyAccepted(await journal.RecordAsync(actor.Agreement, actor.Target, revoked, scope.AgreementRevision, token)).IsActive);
                await RejectNativeRatingPollAsync(source, endpoints, new(scope, settled.ThroughPosition, settled.LatestAcknowledgment), token);
                Assert.Equal(clear, (await ReadAcceptedAsync(target, targetTrack, token)).Accepted);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static async Task<NativeTrackRatingSnapshot> ReadAcceptedAsync(LiteDbDesktopPlaylistStore owner, NativeTrackRatingTarget track,
        CancellationToken token) => MediaSuccess(await ((INativeTrackRatingStore)owner).ReadNativeTrackRatingAsync(track, token));

    private static Task<(NativeRatingDelivery Delivery, DirectNativeRatingAck Ack)> DropNativeRatingAckAsync(LiteDbDesktopPlaylistStore source,
        LiteDbDesktopPlaylistStore target, MediaEndpoints endpoints, DirectNativeEditScope scope, CancellationToken token) =>
        WithPairAsync(endpoints.SenderCertificate, endpoints.ReceiverCertificate, Key(endpoints.ReceiverCertificate), Key(endpoints.SenderCertificate),
            async (server, client, wire) =>
            {
                var openingAuthor = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, endpoints.Sender, endpoints.Receiver, wire);
                var openingRecipient = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, endpoints.Receiver, endpoints.Sender, wire);
                await Task.WhenAll(openingAuthor, openingRecipient);
                var json = DirectNativeRatingJson.Default;
                var poll = JsonSerializer.SerializeToUtf8Bytes(new DirectNativeRatingPoll(scope, 0, null), json.DirectNativeRatingPoll);
                var correlation = Guid.NewGuid();
                await client.WriteAsync(new(DirectPeerControlKind.NativeRatingPoll, scope.AgreementId, correlation, [.. poll]), wire);
                var request = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                var serve = (await openingAuthor).ServeNativeRatingAsync(request, source, wire);
                var payload = Assert.IsType<DirectPeerControlFrame>(await client.ReadAsync(wire));
                Assert.Equal((DirectPeerControlKind.NativeRatingDelivery, scope.AgreementId, correlation),
                    (payload.Kind, payload.ScopeId, payload.CorrelationId));
                var reply = Assert.IsType<DirectNativeRatingReply>(JsonSerializer.Deserialize(payload.Payload.AsSpan(), json.DirectNativeRatingReply));
                Assert.Equal((scope, 0L), (reply.Scope, reply.ThroughPosition));
                var delivery = Assert.IsType<NativeRatingDelivery>(reply.Delivery);
                var ack = MediaSuccess(await target.ApplyDirectNativeRatingAsync(scope, delivery, endpoints.Receiver, endpoints.Sender, token));
                Assert.Equal(NativeRatingDeliveryProtocol.Digest(delivery), ack.DeliveryDigest);
                await client.DisposeAsync();
                await Assert.ThrowsAnyAsync<IOException>(() => serve);
                return (delivery, ack);
            }, token);

    private static Task<bool> RejectNativeRatingPollAsync(LiteDbDesktopPlaylistStore source, MediaEndpoints endpoints,
        DirectNativeRatingPoll poll, CancellationToken token) =>
        WithPairAsync(endpoints.SenderCertificate, endpoints.ReceiverCertificate, Key(endpoints.ReceiverCertificate), Key(endpoints.SenderCertificate),
            async (server, client, wire) =>
            {
                var openingAuthor = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, endpoints.Sender, endpoints.Receiver, wire);
                var openingRecipient = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, endpoints.Receiver, endpoints.Sender, wire);
                await Task.WhenAll(openingAuthor, openingRecipient);
                var body = JsonSerializer.SerializeToUtf8Bytes(poll, DirectNativeRatingJson.Default.DirectNativeRatingPoll);
                await client.WriteAsync(new(DirectPeerControlKind.NativeRatingPoll, poll.Scope.AgreementId, Guid.NewGuid(), [.. body]), wire);
                var frame = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                var author = await openingAuthor;
                await Assert.ThrowsAsync<InvalidDataException>(() => author.ServeNativeRatingAsync(frame, source, wire));
                return true;
            }, token);

    private static Task<bool> PullNativeRatingAsync(LiteDbDesktopPlaylistStore source, LiteDbDesktopPlaylistStore target,
        MediaEndpoints endpoints, DirectNativeRatingPoll poll, CancellationToken token) =>
        WithPairAsync(endpoints.SenderCertificate, endpoints.ReceiverCertificate, Key(endpoints.ReceiverCertificate), Key(endpoints.SenderCertificate),
            async (server, client, wire) =>
            {
                var openingAuthor = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, endpoints.Sender, endpoints.Receiver, wire);
                var openingRecipient = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, endpoints.Receiver, endpoints.Sender, wire);
                await Task.WhenAll(openingAuthor, openingRecipient);
                var pulling = (await openingRecipient).PullNativeRatingAsync(poll, target, wire, token);
                var frame = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                var request = JsonSerializer.Deserialize(frame.Payload.AsSpan(), DirectNativeRatingJson.Default.DirectNativeRatingPoll);
                Assert.Equal(poll, request);
                await Task.WhenAll(pulling, (await openingAuthor).ServeNativeRatingAsync(frame, source, wire));
                return true;
            }, token);
}
