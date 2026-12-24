using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Exercises the normal selected-catalog CQRS route through private edit, revert, exact commit and ordinary local edit.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review uses a signed scope, real app storage and independently scripted native ownership.</remarks>
    [Fact]
    public async Task SelectedNativeReplicaTagCommandsKeepStagedEditsPrivateAndPublishExactLocalReceipts()
    {
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("beets-native-tag-commands-");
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
            var mapping = Assert.Single(MediaSuccess(await store.ReadNativeEntityKeysAsync(actor.Library, binding.LocalCatalogId, token)),
                match => match.EntityKind == NativeEntityKind.Item && match.NativeKey == item.NativeKey);
            var owner = new NativeEditChannelOwner(item);
            var selection = new DirectPeerCatalogTarget(actor.Agreement, binding.LocalCatalogId);
            var context = new RequestContext(Guid.NewGuid(), actor.Source.InstanceId) { DirectCatalog = selection };
            var dispatcher = new DirectPeerCatalogDispatcher(new RequestDispatcher.Builder().Build(), source, actor.Source.InstanceId, binding.MusicRoot,
                new(source, owner));
            var initial = MediaSuccess(await dispatcher.QueryAsync(new GetTrackTags(mapping.StableEntityId), context, token));

            var mode = MediaSuccess(await dispatcher.SendAsync(new SetLibraryBatchMode(true, 0), Command(), token));
            var privateEdit = Edit("title", "Discard this", initial.CatalogRevision);
            Assert.NotNull(MediaSuccess(await dispatcher.SendAsync(privateEdit, Command(), token)).LocalBatch);
            var pending = MediaSuccess(await dispatcher.QueryAsync(new GetTrackTags(mapping.StableEntityId), context, token));
            Assert.Equal((mode.BatchId, "Discard this"), (pending.OverlayBatchId, pending.Tags["title"]));
            Assert.Equal("Discard this", await VisibleTitleAsync());
            Assert.Equal(item.Title, owner.Current.Title);
            Assert.Equal(0, owner.Writes);
            Assert.Equal(0, await ThroughAsync());

            var review = MediaSuccess(await dispatcher.QueryAsync(new GetLibraryBatchReview(), context, token));
            MediaSuccess(await dispatcher.SendAsync(new RevertLibraryBatch(review.Version), Command(), token));
            Assert.Equal(item.Title, MediaSuccess(await dispatcher.QueryAsync(new GetTrackTags(mapping.StableEntityId), context, token)).Tags["title"]);
            Assert.Equal(item.Title, await VisibleTitleAsync());
            Assert.Equal(0, owner.Writes);

            var stageCommand = Command();
            var approvedTitle = Edit("title", "Approved title", initial.CatalogRevision);
            var stage = MediaSuccess(await dispatcher.SendAsync(approvedTitle, stageCommand, token));
            Assert.Equal(stage, MediaSuccess(await dispatcher.SendAsync(approvedTitle, stageCommand, token)));
            Assert.IsType<Outcome<LibraryJobReceipt>.Conflict>(await dispatcher.SendAsync(
                approvedTitle with { ExpectedCatalogRevision = initial.CatalogRevision + 1 }, stageCommand, token));
            Assert.NotNull(MediaSuccess(await dispatcher.SendAsync(Edit("genre", "Approved genre", initial.CatalogRevision), Command(), token)).LocalBatch);
            var ready = MediaSuccess(await dispatcher.QueryAsync(new GetLibraryBatchReview(), context, token));
            Assert.Equal(2, ready.Entries.Length);
            Assert.All(ready.Entries, entry => Assert.IsType<LibraryBatchChange.NativeMetadata>(entry.Change));
            Assert.Equal(0, await ThroughAsync());
            Assert.Equal(0, owner.Writes);
            var commit = MediaSuccess(await dispatcher.SendAsync(new CommitLibraryBatch(new(ready.Version, ready.ReviewId!.Value)), Command(), token));
            Assert.Equal((initial.CatalogRevision + 2, 2L), (commit.CatalogRevision, await ThroughAsync()));
            Assert.Equal(("Approved title", "Approved genre", 2), (owner.Current.Title, owner.Current.Genre, owner.Writes));

            var after = MediaSuccess(await dispatcher.QueryAsync(new GetLibraryBatchMode(), context, token));
            MediaSuccess(await dispatcher.SendAsync(new SetLibraryBatchMode(false, after.Revision), Command(), token));
            var directCommand = Command();
            var direct = Edit("title", "Offline local edit", commit.CatalogRevision);
            var accepted = MediaSuccess(await dispatcher.SendAsync(direct, directCommand, token));
            Assert.Null(accepted.LocalBatch);
            Assert.Equal(binding.LocalCatalogId, accepted.LibraryId);
            Assert.Equal(accepted, MediaSuccess(await dispatcher.SendAsync(direct, directCommand, token)));
            Assert.Equal((3L, 3, "Offline local edit"), (await ThroughAsync(), owner.Writes, owner.Current.Title));
            Assert.Equal(LibraryJobPhase.Published, MediaSuccess(await dispatcher.QueryAsync(new GetLibraryJob(accepted.JobId), context, token)).Phase);
            Assert.IsType<Outcome<TrackTagSnapshot>.Invalid>(await dispatcher.QueryAsync(new GetTrackTags(mapping.StableEntityId),
                context with { DirectCatalog = new DirectPeerCatalogTarget(actor.Agreement, Guid.NewGuid()) }, token));

            CommandContext Command() => new(context, Guid.NewGuid());
            EditTrackTags Edit(string key, string value, long revision) =>
                new(mapping.StableEntityId, ImmutableDictionary<string, string?>.Empty.Add(key, value), revision);
            async Task<long> ThroughAsync() => MediaSuccess(await ((INativeEditOutbox)source).ReadNativeEditDeliveryPositionAsync(
                actor.Library, actor.Agreement, actor.Source.InstanceId, token));
            async Task<string> VisibleTitleAsync()
            {
                var page = MediaSuccess(await dispatcher.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)), context, token));
                return Assert.Single(page.Rows, row => row.Id == mapping.StableEntityId).Title;
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
