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
    /// <summary>Confirms Keep Local only after the author actually supersedes its exact edit or preserves its newer value.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation binds distinct supersession and competing outcomes through pinned mutual TLS.</remarks>
    [Theory]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, true, false, false, false, false)]
    [InlineData(true, true, false, false, false, false)]
    [InlineData(false, true, true, false, false, false)]
    [InlineData(false, true, false, true, false, false)]
    [InlineData(false, true, false, true, true, false)]
    [InlineData(false, true, true, false, false, true)]
    public async Task DirectNativeKeepLocalVerifiesAuthorSupersessionWithoutOriginalApplyAcknowledgment(bool authorChanged, bool removal, bool keepPeer,
        bool reuseNativeKey, bool reuseIdentity, bool loseWorkerReply)
    {
        using var authorCertificate = CreateCertificate();
        using var recipientCertificate = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("beets-keep-local-tls-");
        try
        {
            var actor = new MediaStoreFixture(directory, new(Guid.NewGuid(), Key(authorCertificate)), new(Guid.NewGuid(), Key(recipientCertificate)));
            var directions = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, directions, directions);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target, [.. Enumerable.Repeat((byte)1, 32)],
                [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(2));
            var digest = DirectPeerAgreementProof.GetTermsDigest(transcript);
            var sourceApproval = Sign(authorCertificate, actor.Source.InstanceId, digest, DirectPeerProofKind.Approve);
            var targetApproval = Sign(recipientCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Approve);
            var target = new DirectPeerCatalogTarget(actor.Agreement, actor.TargetCatalog);
            var context = new RequestContext(Guid.NewGuid(), actor.Target.InstanceId);
            var sourceAudio = Path.Combine(actor.SourceRoot, "single.flac");
            var targetAudio = Path.Combine(actor.TargetRoot, "single.flac");
            byte[] audio = [1, 3, 5, 7];
            await File.WriteAllBytesAsync(sourceAudio, audio, token);
            await File.WriteAllBytesAsync(targetAudio, audio, token);
            DirectNativeEditFrame original;
            PlaylistSavedReceipt? localPlaylist = null;
            PlaylistSavedReceipt? sourcePlaylist = null;
            Guid stableItem;
            Guid sourceCatalog;
            long removedNativeKey;
            string originalIdentity;
            Guid conflictId;
            NativeEditChannelOwner writer;
            NativeEditChannelOwner reader;
            DirectNativeLocalResolutionOffer? retainedOffer = null;
            using (var source = actor.OpenSource())
            using (var recipient = actor.OpenTarget())
            {
                var endpoints = new MediaEndpoints(authorCertificate, recipientCertificate, new(source, TimeProvider.System), new(recipient, TimeProvider.System),
                    actor.Source, actor.Target);
                await PrepareOwnedMediaBaselineAsync(actor, source, recipient, endpoints, transcript, sourceApproval, targetApproval, token);
                var binding = Assert.IsType<NativeLibraryBinding>(MediaSuccess(await ((INativeLibraryBindingStore)source).ReadNativeLibraryBindingAsync(source.StoreId, token)));
                var locations = new NativeLibraryLocations(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot);
                var observed = await new NativeBaselineTransportFixture(new string('A', 64)).ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token);
                var before = Assert.Single(observed.Inspection!.Items, row => row.RelativeAudioPath == "single.flac");
                var mapping = Assert.Single(MediaSuccess(await ((INativeLibraryBindingStore)source).ReadNativeEntityKeysAsync(actor.Library,
                    binding.LocalCatalogId, token)), row => row.EntityKind == NativeEntityKind.Item && row.NativeKey == before.NativeKey);
                var local = Assert.IsType<NativeEntityKey>(MediaSuccess(await ((INativeLibraryBindingStore)recipient).ReadNativeEntityKeyAsync(actor.Library,
                    actor.TargetCatalog, NativeEntityKind.Item, mapping.StableEntityId, token)));
                stableItem = mapping.StableEntityId;
                removedNativeKey = before.NativeKey;
                originalIdentity = before.IdentityDigest;
                sourceCatalog = binding.LocalCatalogId;
                if (removal)
                {
                    sourcePlaylist = await SaveRetainedDirectConflictPlaylistAsync(source, actor.Library, actor.Source.InstanceId,
                        new(actor.Agreement, sourceCatalog), stableItem, token);
                    localPlaylist = await SaveRetainedDirectConflictPlaylistAsync(recipient, actor.Library, actor.Target.InstanceId,
                        target, stableItem, token);
                }
                writer = new(before) { ReuseRemovedNativeKey = reuseNativeKey, ReuseRemovedIdentityDigest = reuseIdentity };
                reader = new(before with { NativeKey = local.NativeKey, IdentityDigest = local.NativeIdentityDigest, Title = "Keep this local value" });
                var author = new DirectNativeMetadataReconciler(source, writer);
                var receiver = new DirectNativeMetadataReconciler(recipient, reader);
                var scope = Assert.Single(MediaSuccess(await receiver.ReadPendingScopesAsync(actor.Target, token))).Inbound;
                var edit = new NativeApplyIntent(1, new(actor.Library, actor.Agreement, actor.Source.InstanceId, Guid.NewGuid()), binding.LocalCatalogId,
                    NativeEntityKind.Item, mapping.StableEntityId, before, removal ? null : before with { Title = "Originally sent" }, null, mapping.LastObservedRevision);
                await CommitNativeChannelAuthorEdit(source, actor.Source, writer, edit, token);
                original = Assert.IsType<DirectNativeEditFrame>(MediaSuccess(await author.ReadOutboundAsync(new(scope, 1), actor.Source, actor.Target, token)));
                var held = Assert.IsType<Outcome<DirectNativeEditAck>.Conflict>(await receiver.ApplyInboundAsync(original, actor.Target, actor.Source, token));
                Assert.Equal("direct-native-edit-conflict-held", held.Code);
                Assert.Equal(!removal, writer.IsPresent);
                if (authorChanged)
                    writer.ReplaceWithCompeting(writer.Current with { Title = "Author's newer edit" });
                var readerLocal = new DirectNativeMetadataKeepLocal(recipient, reader);
                var conflict = Assert.Single(MediaSuccess(await new DirectNativeMetadataConflictHandlers(recipient).HandleAsync(
                    new GetDirectNativeMetadataConflicts(target), context, token)));
                conflictId = conflict.Token.ConflictId;
                if (removal)
                {
                    Assert.Null(conflict.Peer);
                    var reviewedChoice = MediaSuccess(await new DirectNativeMetadataConflictHandlers(recipient).HandleAsync(
                        new ReviewDirectNativeMetadataResolution(target, conflict.Token,
                            keepPeer ? DirectNativeMetadataChoice.KeepPeer : DirectNativeMetadataChoice.KeepLocal), context, token));
                    if (keepPeer)
                        Assert.Null(reviewedChoice.SelectedValue);
                    else
                        Assert.Equal("Keep this local value", reviewedChoice.SelectedValue?.Title);
                }
                if (keepPeer)
                {
                    var peerHandler = new DirectNativeMetadataResolutionHandler(new DirectNativeMetadataKeepPeer(recipient, reader));
                    reader.RetainsRemovalOutcome = false;
                    reader.DropFirstApplyReply = loseWorkerReply;
                    var first = await peerHandler.HandleAsync(new(target, conflict.Token), new(context, Guid.NewGuid()), token);
                    Assert.False(reader.IsPresent);
                    Assert.Equal(1, reader.Writes);
                    if (loseWorkerReply)
                    {
                        Assert.IsType<Outcome<DirectNativeMetadataResolutionReceipt>.DependencyFailure>(first);
                        var unresolved = Assert.IsType<Outcome<DirectNativeMetadataResolutionReceipt>.Conflict>(await peerHandler.HandleAsync(
                            new(target, conflict.Token), new(context, Guid.NewGuid()), token));
                        Assert.Equal("native-removal-readback-unattributed", unresolved.Code);
                        Assert.Equal(1, reader.Writes);
                        Assert.Equal(0L, MediaSuccess(await receiver.ReadInboundPositionAsync(scope, actor.Target, actor.Source, token)));
                        Assert.Null(MediaSuccess(await receiver.ReadInboundAcknowledgmentAsync(scope, 1, actor.Target, actor.Source, token)));
                        var unchanged = Assert.IsType<NativeEntityKey>(MediaSuccess(await ((INativeLibraryBindingStore)recipient).ReadNativeEntityKeyAsync(
                            actor.Library, actor.TargetCatalog, NativeEntityKind.Item, stableItem, token)));
                        Assert.Equal(local, unchanged);
                        Assert.Equal(audio, await File.ReadAllBytesAsync(sourceAudio, token));
                        Assert.Equal(audio, await File.ReadAllBytesAsync(targetAudio, token));
                        return;
                    }
                    var resolution = MediaSuccess(first);
                    Assert.Equal((conflictId, edit.Key.OperationId, 1L), (resolution.LocalResolutionOperation.OperationId,
                        resolution.Acknowledgment.Acknowledgment.Key.OperationId, resolution.Acknowledgment.Acknowledgment.Position));
                    Assert.Equal(resolution, MediaSuccess(await peerHandler.HandleAsync(new(target, conflict.Token), new(context, Guid.NewGuid()), token)));
                    var awaiting = Assert.IsType<NativeEditDelivery>(MediaSuccess(await ((INativeEditOutbox)source).ReadNativeEditDeliveryAsync(actor.Library,
                        actor.Agreement, actor.Source.InstanceId, actor.Target.InstanceId, 1, token)));
                    Assert.Null(awaiting.AcknowledgedNativeRevision);
                }
                else
                {
                    var command = new KeepDirectNativeLocalMetadata(target, conflict.Token);
                    var admission = MediaSuccess(await readerLocal.HandleAsync(command, new(context, Guid.NewGuid()), token));
                    Assert.Equal((conflict.Token.ConflictId, edit.Key.OperationId, 1L), (admission.ConflictId, admission.IncomingOperationId, admission.IncomingPosition));
                    var pending = Assert.IsType<DirectNativeLocalResolutionWork>(MediaSuccess(await readerLocal.ReadPendingAsync(scope, actor.Target, actor.Source, token)));
                    retainedOffer = pending.Offer;
                    var writerLocal = new DirectNativeMetadataKeepLocal(source, writer);
                    if (reuseIdentity)
                    {
                        var rejected = Assert.IsType<Outcome<DirectNativeLocalResolutionResult>.Conflict>(
                            await writerLocal.ConfirmAsAuthorAsync(retainedOffer, actor.Source, actor.Target, token));
                        Assert.Equal("native-apply-owner-key-conflict", rejected.Code);
                        Assert.Equal(2, writer.Writes);
                        Assert.Equal(0L, MediaSuccess(await receiver.ReadInboundPositionAsync(scope, actor.Target, actor.Source, token)));
                        var pinned = Assert.IsType<NativeEntityKey>(MediaSuccess(await ((INativeLibraryBindingStore)source).ReadNativeEntityKeyAsync(
                            actor.Library, sourceCatalog, NativeEntityKind.Item, stableItem, token)));
                        Assert.Equal((removedNativeKey, originalIdentity, 2L), (pinned.NativeKey, pinned.NativeIdentityDigest, pinned.LastObservedRevision));
                        var originalDelivery = Assert.IsType<NativeEditDelivery>(MediaSuccess(await ((INativeEditOutbox)source).ReadNativeEditDeliveryAsync(
                            actor.Library, actor.Agreement, actor.Source.InstanceId, actor.Target.InstanceId, 1, token)));
                        Assert.Null(originalDelivery.AcknowledgedNativeRevision);
                        Assert.Equal(audio, await File.ReadAllBytesAsync(sourceAudio, token));
                        Assert.Equal(audio, await File.ReadAllBytesAsync(targetAudio, token));
                        return;
                    }
                    await WithPairAsync(authorCertificate, recipientCertificate, Key(recipientCertificate), Key(authorCertificate), async (server, client, wire) =>
                    {
                        var offering = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, actor.Target, actor.Source, wire);
                        var authorSide = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, actor.Source, actor.Target, wire);
                        await Task.WhenAll(offering, authorSide);
                        var offer = (await offering).OfferNativeLocalResolutionAsync(pending, readerLocal, wire, token);
                        var request = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                        Assert.Equal(DirectPeerControlKind.NativeResolutionOfferHeader, request.Kind);
                        await Task.WhenAll(offer, (await authorSide).ServeNativeLocalResolutionAsync(request, writerLocal, wire));
                        return true;
                    }, token);
                }
            }

            using var reopenedSource = actor.OpenSource();
            using var reopenedRecipient = actor.OpenTarget();
            var inbound = original.Scope;
            var reopenedReader = new DirectNativeMetadataReconciler(reopenedRecipient, reader);
            var reopenedAuthor = new DirectNativeMetadataReconciler(reopenedSource, writer);
            var actual = MediaSuccess(await reopenedReader.ReadInboundProgressAsync(inbound, actor.Target, actor.Source, token));
            var review = MediaSuccess(await new DirectNativeMetadataConflictHandlers(reopenedRecipient).HandleAsync(new GetDirectNativeMetadataConflicts(target), context, token));
            if (removal)
            {
                var sourceLists = new DirectNativeCatalogPlaylists(reopenedSource,
                    new(actor.Library, actor.Source.InstanceId) { IsDirectPeer = true, NativeDirectCatalog = new(actor.Agreement, sourceCatalog) });
                var targetLists = new DirectNativeCatalogPlaylists(reopenedRecipient,
                    new(actor.Library, actor.Target.InstanceId) { IsDirectPeer = true, NativeDirectCatalog = target });
                var sourceSaved = MediaSuccess(await sourceLists.ReadAsync(sourcePlaylist!.PlaylistId, token));
                var targetSaved = MediaSuccess(await targetLists.ReadAsync(localPlaylist!.PlaylistId, token));
                Assert.Equal(stableItem, Assert.Single(sourceSaved.Entries).TrackId);
                Assert.Equal(stableItem, Assert.Single(targetSaved.Entries).TrackId);
                Assert.Equal(audio, await File.ReadAllBytesAsync(sourceAudio, token));
                Assert.Equal(audio, await File.ReadAllBytesAsync(targetAudio, token));
            }
            if (keepPeer)
            {
                Assert.False(writer.IsPresent);
                Assert.False(reader.IsPresent);
                Assert.Equal((1, 1), (writer.Writes, reader.Writes));
                Assert.Empty(review);
                Assert.Equal(1, actual.ThroughPosition);
                var acknowledgment = Assert.IsType<DirectNativeEditAck>(actual.LatestAcknowledgment);
                Assert.Equal(acknowledgment, MediaSuccess(await reopenedReader.ReadInboundAcknowledgmentAsync(inbound, 1, actor.Target, actor.Source, token)));
                Assert.True(MediaSuccess(await reopenedAuthor.AcknowledgeOutboundAsync(acknowledgment, actor.Source, actor.Target, token)));
                var acknowledged = Assert.IsType<NativeEditDelivery>(MediaSuccess(await ((INativeEditOutbox)reopenedSource).ReadNativeEditDeliveryAsync(
                    actor.Library, actor.Agreement, actor.Source.InstanceId, actor.Target.InstanceId, 1, token)));
                Assert.Equal(acknowledgment.Acknowledgment.AcceptedNativeRevision, acknowledged.AcknowledgedNativeRevision);
                return;
            }
            Assert.Null(actual.LatestAcknowledgment);
            Assert.Null(MediaSuccess(await reopenedReader.ReadInboundAcknowledgmentAsync(inbound, 1, actor.Target, actor.Source, token)));
            var delivery = Assert.IsType<NativeEditDelivery>(MediaSuccess(await ((INativeEditOutbox)reopenedSource).ReadNativeEditDeliveryAsync(actor.Library,
                actor.Agreement, actor.Source.InstanceId, actor.Target.InstanceId, 1, token)));
            Assert.Null(delivery.AcknowledgedNativeRevision);
            Assert.Equal(0, reader.Writes);
            Assert.Equal("Keep this local value", reader.Current.Title);
            var replay = MediaSuccess(await new DirectNativeMetadataKeepLocal(reopenedSource, writer).ConfirmAsAuthorAsync(Assert.IsType<DirectNativeLocalResolutionOffer>(retainedOffer),
                actor.Source, actor.Target, token));
            if (authorChanged)
            {
                Assert.Equal("Author's newer edit", writer.Current.Title);
                Assert.Equal(1, writer.Writes);
                Assert.Equal(0, actual.ThroughPosition);
                Assert.Null(actual.LatestSupersession);
                Assert.Equal("Author's newer edit", Assert.Single(review).AuthorCompetition?.CompetingValue?.Title);
                Assert.Equal(DirectNativeLocalResolutionStatus.Competing, replay.Status);
                return;
            }

            Assert.Equal("Keep this local value", writer.Current.Title);
            Assert.Equal(2, writer.Writes);
            if (removal)
            {
                Assert.True(writer.IsPresent);
                Assert.Equal(reuseNativeKey, removedNativeKey == writer.Current.NativeKey);
                Assert.NotEqual(originalIdentity, writer.Current.IdentityDigest);
                Assert.Equal(conflictId, replay.AuthorVerification?.Operation.OperationId);
                var mapping = Assert.IsType<NativeEntityKey>(MediaSuccess(await ((INativeLibraryBindingStore)reopenedSource).ReadNativeEntityKeyAsync(
                    actor.Library, sourceCatalog, NativeEntityKind.Item, stableItem, token)));
                Assert.Equal((writer.Current.NativeKey, writer.Current.IdentityDigest, 3L),
                    (mapping.NativeKey, mapping.NativeIdentityDigest, mapping.LastObservedRevision));
            }
            Assert.Empty(review);
            Assert.Equal(1, actual.ThroughPosition);
            var proof = Assert.IsType<DirectNativeSupersession>(actual.LatestSupersession);
            Assert.Equal(DirectNativeLocalResolutionStatus.Superseded, replay.Status);
            Assert.Equal(DirectNativeKeepLocalEvidence.Confirmation(replay), proof);
            Assert.True(MediaSuccess(await reopenedAuthor.VerifyAuthorSupersessionAsync(proof, actor.Source, actor.Target, token)));
            var fakeAck = new DirectNativeEditAck(inbound, new(delivery.Key, actor.Agreement, actor.Target.InstanceId, 1, delivery.Approval.ApprovedIntentDigest, 2));
            Assert.IsType<Outcome<bool>.Conflict>(await reopenedAuthor.AcknowledgeOutboundAsync(fakeAck, actor.Source, actor.Target, token));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<PlaylistSavedReceipt> SaveRetainedDirectConflictPlaylistAsync(LiteDbDesktopPlaylistStore store, Guid library,
        Guid origin, DirectPeerCatalogTarget target, Guid stableItem, CancellationToken token)
    {
        var owner = new DirectNativeCatalogPlaylists(store, new(library, origin) { IsDirectPeer = true, NativeDirectCatalog = target });
        var commands = new PlaylistWorkspaceHandlers(owner, owner, owner, owner, origin);
        var context = new RequestContext(Guid.NewGuid(), origin) { DirectCatalog = target };
        var draft = MediaSuccess(await commands.HandleAsync(new CreatePlaylistDraft(new PlaylistDraftSource.QueueSnapshot(Guid.NewGuid(), 1,
            [stableItem])), new(context, Guid.NewGuid()), token));
        return MediaSuccess(await commands.HandleAsync(new SavePlaylist(draft.DraftId, "Retained occurrence", draft.Revision, null),
            new(context, Guid.NewGuid()), token));
    }
}
