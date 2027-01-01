using System.Collections.Immutable;
using System.Net;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native;
using LiteDB;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;
using static BeetsMan.Testing.NativeReplicaAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    private static readonly Guid CompleteAlbum = Guid.Parse("8ba81de8-01ca-42aa-a7f3-1316759b5021");
    private static readonly Guid CompleteTrackOne = Guid.Parse("cc58b5d8-da1f-4d27-a220-87ec92b8b601");
    private static readonly Guid CompleteTrackTwo = Guid.Parse("cc58b5d8-da1f-4d27-a220-87ec92b8b602");
    private static readonly Guid CompletePrivateItem = Guid.Parse("c7f9a845-4d93-44a6-8b06-c06e35c04590");
    private static readonly Guid CompleteReservation = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly string[] CompletePaths = ["artist/track-1.flac", "artist/track-2.flac"];
    private static readonly string[] CompleteOriginalTitles = ["Track one", "Track two"];
    private static readonly string[] CompleteAcceptedTitles = ["Track one from source", "Track two from receiver"];
    private static readonly byte[][] CompleteMedia = [[11, 12, 13], [21, 22, 23]];
    private static readonly Guid[] CompleteItems = [CompleteTrackOne, CompleteTrackTwo];

    /// <summary>Binds the approved complete native Direct replica, offline edits and reconnection through both normal Desktop workspaces.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-full-replica and TEST-LIBRARYREPLICA-001#ac-mock-then-bind exercise both stock owners, retained audio and exact listener records.</remarks>
    /// <remarks>2026-12-31: Verify the received playlist's explicit and absent Album contexts when both native Desktops open it after restart for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    /// <remarks>2026-12-31: Verify the scoped rating publication and reopened recipient rating without changing media or native tags for FR-MUSICGRID-001#ac-rating-batch.</remarks>
    [Fact]
    public async Task DirectCompleteWritableCopiesBindApprovedOfflineScenario()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var receiverProfile = directory.CreateSubdirectory("complete-native-target");
        var privateLibrary = Guid.NewGuid();
        var sourceCatalog = Guid.NewGuid();
        var receivingCatalog = Guid.NewGuid();
        var worker = new NativeLibraryProcessClient(NativeCatalogRemovalIntegrationTests.CreateStockWorkerStartInfo);
        var source = await SeedCompleteNativeOwnerAsync(directory, library, sourceCatalog, worker, privateOwner: false, token);
        var receiver = await SeedCompleteNativeOwnerAsync(receiverProfile, privateLibrary, Guid.NewGuid(), worker, privateOwner: true, token);
        var privatePath = Path.Combine(receiver.Settings.MusicRoot, "private.flac");
        var privateMetadata = Fingerprint(receiver.Location.CatalogPath);
        var incoming = receiverProfile.CreateSubdirectory("complete-native-incoming").FullName;
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var receiverVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        Guid agreement;
        PlaylistVersion playbackQueue;
        await using (var firstDesktop = OpenCompleteNativeDesktop(source, sourceVault, worker, new SharedFileOutput()))
        await using (var secondDesktop = OpenCompleteNativeDesktop(receiver, receiverVault, worker, new SharedFileOutput()))
        {
            var started = Success(await firstDesktop.StartAsync(token));
            var first = Assert.IsAssignableFrom<IRequestDispatcher>(started.Workspace);
            var second = await OpenAsync(secondDesktop, token);
            agreement = await EnrollCompleteNativeOwnersAsync(first, second, sourceCatalog, receivingCatalog, incoming, token);
            var sourceContext = Request() with { DirectCatalog = new(agreement, sourceCatalog) };
            var receivingContext = Request() with { DirectCatalog = new(agreement, receivingCatalog) };
            var seedQueue = await SaveCompletePlaylistAsync(first, sourceContext, Assert.IsType<Guid>(started.PlaybackSessionId),
                [CompleteTrackOne, CompleteTrackTwo], [CompleteAlbum, null], "Playback fixture", token);
            var shared = await WaitForAsync(async () => await second.QueryAsync(new GetPublishedPlaylist(seedQueue.Receipt.PlaylistId),
                receivingContext, token) is Outcome<PublishedPlaylist>.Success { Value: var copy } ? copy : null, token);
            Assert.Equal(seedQueue.Entries.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)),
                shared.Entries.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)));
            playbackQueue = shared.Version;
            await DisableCompleteDiscoveryAsync(first, token);
            await DisableCompleteDiscoveryAsync(second, token);
        }

        // Read stock allocator identities from the owning baseline mappings before reopening either interactive workspace.
        var firstOwner = await ReadCompleteOwnerAsync(source.Settings, sourceCatalog, token);
        var secondOwner = await ReadCompleteOwnerAsync(receiver.Settings, receivingCatalog, token);
        Assert.NotEqual(firstOwner.Key(CompleteTrackOne).NativeKey, secondOwner.Key(CompleteTrackOne).NativeKey);
        var firstOutput = new SharedFileOutput();
        var secondOutput = new SharedFileOutput();
        using var hostProbe = new OfflineHostProbe();
        using var hostClient = new HttpClient(hostProbe, disposeHandler: false);
        var blockedHost = new DesktopHostBinding(new Uri("https://offline-library.invalid/"), hostClient, new OfflineHostCredentials());
        await using var offlineFirst = OpenCompleteNativeDesktop(source, sourceVault, worker, firstOutput, blockedHost);
        await using var offlineSecond = OpenCompleteNativeDesktop(receiver, receiverVault, worker, secondOutput, blockedHost);
        var firstReady = Success(await offlineFirst.StartAsync(token));
        var secondReady = Success(await offlineSecond.StartAsync(token));
        var firstBus = Assert.IsAssignableFrom<IRequestDispatcher>(firstReady.Workspace);
        var secondBus = Assert.IsAssignableFrom<IRequestDispatcher>(secondReady.Workspace);
        var firstScope = new CompleteDirectScope(firstBus, Request() with { DirectCatalog = new(agreement, sourceCatalog) },
            Assert.IsType<Guid>(firstReady.PlaybackSessionId), firstOwner);
        var secondScope = new CompleteDirectScope(secondBus, Request() with { DirectCatalog = new(agreement, receivingCatalog) },
            Assert.IsType<Guid>(secondReady.PlaybackSessionId), secondOwner);
        var firstOffline = await ReadAsync(firstBus, token);
        var secondOffline = await ReadAsync(secondBus, token);
        Assert.False(firstOffline.Discovery.IsRunning);
        Assert.False(secondOffline.Discovery.IsRunning);
        var firstActor = Assert.IsType<DirectPeerIdentity>(firstOffline.LocalIdentity).InstanceId;
        var secondActor = Assert.IsType<DirectPeerIdentity>(secondOffline.LocalIdentity).InstanceId;
        var firstBefore = await ObserveCompleteNativeCopyAsync(firstScope, "source-a", worker, token);
        var secondBefore = await ObserveCompleteNativeCopyAsync(secondScope, "receiver", worker, token);
        var firstPlay = await PlayCompleteNativeAsync(firstScope, playbackQueue, CompleteTrackOne, token);
        var secondPlay = await PlayCompleteNativeAsync(secondScope, playbackQueue, CompleteTrackTwo, token);
        var firstChange = await ApproveCompleteTitleAsync(firstScope, CompleteTrackOne, CompleteAcceptedTitles[0], worker, checkUnapproved: true, token);
        var favorite = Success(await firstBus.QueryAsync(new GetFavorite(CompleteTrackOne), firstScope.Request, token));
        Assert.True(Success(await firstBus.SendAsync(new SetFavorite(CompleteTrackOne, true, favorite.Revision), firstScope.Command(), token)).IsFavorite);
        var secondChange = await ApproveCompleteTitleAsync(secondScope, CompleteTrackTwo, CompleteAcceptedTitles[1], worker, checkUnapproved: false, token);
        var playlist = await SaveCompletePlaylistAsync(secondBus, secondScope.Request, secondScope.Session,
            [CompleteTrackTwo, CompleteTrackOne, CompleteTrackTwo], [null, CompleteAlbum, null], "Complete replica fixture", token);
        var hostOnly = await firstBus.SendAsync(new StartImport(library, Guid.NewGuid()), Command(), token);
        var hostCalls = hostProbe.Requests;
        Assert.Equal(CompleteOriginalTitles[1], (await ReadCompleteTitlesAsync(firstOwner, worker, token))[1]);
        Assert.Equal(CompleteOriginalTitles[0], (await ReadCompleteTitlesAsync(secondOwner, worker, token))[0]);

        var received = await RejoinAndObserveCompleteEffectsAsync(firstScope, secondScope, firstPlay, secondPlay, playlist, worker, token);
        var (acceptedRating, publishedRevision, ratingOperation) = await PublishCompleteNativeRatingAsync(firstScope, secondScope, worker, token)
            .ConfigureAwait(true);
        await offlineFirst.DisposeAsync();
        await offlineSecond.DisposeAsync();
        await VerifyReopenedCompleteNativeRatingAsync(receiver.Settings, secondOwner.Binding, acceptedRating, publishedRevision, token)
            .ConfigureAwait(true);
        AssertPersistedDirectNativeAgreement(source.Settings, agreement, firstOwner.Binding, secondActor);
        AssertPersistedDirectNativeAgreement(receiver.Settings, agreement, secondOwner.Binding, firstActor);
        AssertPersistedDirectPlaylistDraft(receiver.Settings, agreement, secondOwner.Binding, playlist);
        var firstPublished = await ReadCompleteAuthoredTitleAsync(source.Settings, firstOwner, agreement, firstActor, secondActor, CompleteTrackOne, token);
        var secondPublished = await ReadCompleteAuthoredTitleAsync(receiver.Settings, secondOwner, agreement, secondActor, firstActor, CompleteTrackTwo, token);
        var namedOperations = new List<string>();
        if (firstPublished == received.SecondTitles[0])
            namedOperations.Add("desktop-title");
        if (received.Favorite == "track-1")
            namedOperations.Add("desktop-favorite");
        if (secondPublished == received.FirstTitles[1])
            namedOperations.Add("receiver-title");
        if (received.Playlist == "track-2,track-1,track-2")
            namedOperations.Add("host-playlist-order");
        if (received.History == "track-2")
            namedOperations.Add("host-history");
        Assert.Equal(privateMetadata, Fingerprint(receiver.Location.CatalogPath));
        var originalPrivate = new[] { "private.flac:" + Digest([90, 91, 92]) };
        var privateFiles = new[] { "private.flac:" + Fingerprint(privatePath) };
        var rows = CountCompleteShadowRows(source.Settings) + CountCompleteShadowRows(receiver.Settings);
        CompleteWritableCopies(new("direct-sync",
                [firstBefore with { Writable = firstChange.Accepted }, secondBefore with { Writable = secondChange.Accepted }],
                [.. namedOperations], received.FirstTitles, privateFiles, hostCalls, rows, firstChange.Accepted, secondChange.Accepted,
                hostOnly is Outcome<LibraryJobReceipt>.Success, received.SecondTitles, received.Playlist, received.Favorite, received.History,
                [new("source-a", "track-1", Assert.Single(firstOutput.Files).Path), new("receiver", "track-2", Assert.Single(secondOutput.Files).Path)],
                firstChange.UnapprovedDenied),
            "direct-sync", [ExpectedCopy("source-a", source.Settings.MusicRoot, firstOwner), ExpectedCopy("receiver", incoming, secondOwner)],
            ["desktop-title", "desktop-favorite", "receiver-title", "host-playlist-order", "host-history"], CompleteAcceptedTitles, originalPrivate,
            [new("source-a", "track-1", LocalMediaPath(source.Settings.MusicRoot, CompletePaths[0])),
             new("receiver", "track-2", LocalMediaPath(incoming, CompletePaths[1]))]);
        using var receiptDeadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        receiptDeadline.CancelAfter(TimeSpan.FromSeconds(30));
        await VerifyReopenedDirectRatingReceiptAsync(source.Settings, receiver.Settings, agreement, firstActor, secondActor,
            ratingOperation, publishedRevision, acceptedRating, worker, receiptDeadline.Token);
    }

    /// <summary>Publishes a rating through the two native peers and verifies the accepted stable recording and unchanged media.</summary>
    /// <remarks>2026-12-31: Bind FR-MUSICGRID-001#ac-rating-batch and TEST-RECORDS-002 to the normal Direct workspace and stock catalog owners.</remarks>
    /// <remarks>2027-01-01: TEST-RECORDS-002#ac-direct-rating-publication-reopen pinpoints the exact accepted operation and preserves an existing favorite.</remarks>
    private static async Task<(TrackRatingState Recipient, long PublishedRevision, Guid OperationId)> PublishCompleteNativeRatingAsync(CompleteDirectScope source, CompleteDirectScope target,
        INativeLibraryWorker worker, CancellationToken token)
    {
        var before = await ObserveCompleteNativeCopyAsync(source, "rating-source", worker, token).ConfigureAwait(false);
        var beforeRecipient = await ObserveCompleteNativeCopyAsync(target, "rating-recipient", worker, token).ConfigureAwait(false);
        var favoriteQuery = new GetFavorite(CompleteTrackOne);
        var originalFavorite = Success(await target.Bus.QueryAsync(favoriteQuery, target.Request, token).ConfigureAwait(false));
        Assert.True(originalFavorite.IsFavorite);
        var query = new GetTrackRating(CompleteTrackOne);
        var initial = Success(await source.Bus.QueryAsync(query, source.Request, token).ConfigureAwait(false));
        var recipientInitial = Success(await target.Bus.QueryAsync(query, target.Request, token).ConfigureAwait(false));
        Assert.Null(recipientInitial.Rating);
        var edit = new SetTrackRating(CompleteTrackOne, initial.TrackRevision, 4);
        var operation = source.Command();
        var accepted = Success(await source.Bus.SendAsync(edit, operation, token).ConfigureAwait(false));
        Assert.Equal((CompleteTrackOne, (int?)4), (accepted.TrackId, accepted.Rating));
        Assert.Null(accepted.Stage);
        Assert.True(accepted.TrackRevision > initial.TrackRevision);
        Assert.Equal(accepted, Success(await source.Bus.SendAsync(edit, operation, token).ConfigureAwait(false)));
        Assert.IsType<Outcome<TrackRatingState>.Conflict>(await source.Bus.SendAsync(edit with { Rating = 2 }, source.Command(), token)
            .ConfigureAwait(false));
        var recipient = await WaitForAsync(async () =>
        {
            var observed = Success(await target.Bus.QueryAsync(query, target.Request, token).ConfigureAwait(false));
            return observed.Rating == accepted.Rating ? observed : null;
        }, token).ConfigureAwait(false);
        Assert.Equal((accepted.TrackId, accepted.Rating), (recipient.TrackId, recipient.Rating));
        Assert.True(recipient.TrackRevision >= Math.Max(recipientInitial.TrackRevision, accepted.TrackRevision));
        var after = await ObserveCompleteNativeCopyAsync(source, before.Device, worker, token).ConfigureAwait(false);
        var afterRecipient = await ObserveCompleteNativeCopyAsync(target, beforeRecipient.Device, worker, token).ConfigureAwait(false);
        Assert.Equal(before.Tracks.ToArray(), after.Tracks.ToArray());
        Assert.Equal(beforeRecipient.Tracks.ToArray(), afterRecipient.Tracks.ToArray());
        Assert.Equal(originalFavorite, Success(await target.Bus.QueryAsync(favoriteQuery, target.Request, token).ConfigureAwait(false)));
        return (recipient, accepted.TrackRevision, operation.OperationId);
    }

    /// <summary>Reopens the rating feed and checks the exact author's delivery against its recipient acknowledgment.</summary>
    /// <remarks>2027-01-01: TEST-RECORDS-002#ac-direct-rating-publication-reopen binds the original operation, revision, recipient, and delivery digest, and rejects a substituted recipient.</remarks>
    private static async Task VerifyReopenedDirectRatingReceiptAsync(BootstrapSettings sourceSettings, BootstrapSettings recipientSettings,
        Guid agreement, Guid authorInstance, Guid recipientInstance, Guid operation, long revision, TrackRatingState accepted,
        INativeLibraryWorker worker, CancellationToken token)
    {
        using var source = LiteDbDesktopPlaylistStore.Open(sourceSettings.DatabasePath, allowCreate: false);
        using var recipient = LiteDbDesktopPlaylistStore.Open(recipientSettings.DatabasePath, allowCreate: false);
        var author = Success(await ((IWriteUnitOfWork<IDirectPeerIdentityRepository>)source).ExecuteAsync(
            repository => new Outcome<DirectPeerPublicIdentity>.Success(Assert.IsType<DirectPeerIdentityRecord>(repository.Find()).Identity), token));
        var target = Success(await ((IWriteUnitOfWork<IDirectPeerIdentityRepository>)recipient).ExecuteAsync(
            repository => new Outcome<DirectPeerPublicIdentity>.Success(Assert.IsType<DirectPeerIdentityRecord>(repository.Find()).Identity), token));
        Assert.Equal((authorInstance, recipientInstance), (author.InstanceId, target.InstanceId));
        var lanes = Success(await new DirectNativeMetadataReconciler(recipient, worker).ReadPendingScopesAsync(target, token));
        var scope = Assert.Single(lanes, lane => lane.Inbound.AgreementId == agreement && lane.Peer.InstanceId == authorInstance).Inbound;
        Assert.Equal((agreement, authorInstance, recipientInstance),
            (scope.AgreementId, scope.AuthorInstanceId, scope.RecipientInstanceId));
        var progress = Success(await recipient.ReadDirectNativeRatingProgressAsync(scope, target, author, token));
        var receipt = Assert.IsType<DirectNativeRatingAck>(progress.LatestAcknowledgment);
        Assert.Equal((scope, 1L, operation), (receipt.Scope, receipt.Position, receipt.OperationId));
        Assert.Equal(receipt.Position, progress.ThroughPosition);
        var delivery = Assert.IsType<NativeRatingDelivery>(Success(await source.ReadNextDirectNativeRatingAsync(
            scope, receipt.Position - 1, author, target, token)));
        Assert.Equal((operation, recipientInstance, accepted.TrackId, accepted.Rating, revision),
            (delivery.Operation.OperationId, delivery.RecipientInstanceId, delivery.StableTrackId, delivery.Accepted.Rating,
                delivery.Accepted.AcceptedTrackRevision));
        Assert.Equal(NativeRatingDeliveryProtocol.Digest(delivery), receipt.DeliveryDigest);
        var wrongScope = scope with { RecipientInstanceId = Guid.NewGuid() };
        Assert.IsType<Outcome<DirectNativeRatingProgress>.Invalid>(await recipient.ReadDirectNativeRatingProgressAsync(wrongScope, target, author, token));
        Assert.Equal(progress, Success(await recipient.ReadDirectNativeRatingProgressAsync(scope, target, author, token)));
    }

    /// <summary>Reads the received rating after both workspace services and their original stores have closed.</summary>
    /// <remarks>2026-12-31: Verify durable scoped received state for FR-MUSICGRID-001#ac-rating-batch under the exact recipient catalog.</remarks>
    private static async Task VerifyReopenedCompleteNativeRatingAsync(BootstrapSettings settings, NativeLibraryBinding binding,
        TrackRatingState accepted, long publishedRevision, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(settings.DatabasePath, allowCreate: false);
        var reader = (INativeLibraryBindingStore)store;
        var mapping = Assert.IsType<NativeEntityKey>(Success(await reader.ReadNativeEntityKeyAsync(binding.LibraryId, binding.LocalCatalogId,
            NativeEntityKind.Item, accepted.TrackId, token).ConfigureAwait(false)));
        var target = new NativeTrackRatingTarget(binding.LibraryId, binding.LocalCatalogId, mapping.StableEntityId, mapping.NativeKey,
            mapping.NativeIdentityDigest);
        var snapshot = Success(await ((INativeTrackRatingStore)store).ReadNativeTrackRatingAsync(target, token).ConfigureAwait(false));
        var reopened = Assert.IsType<NativeAcceptedTrackRating>(snapshot.Accepted);
        Assert.Equal((accepted.TrackId, accepted.Rating, accepted.TrackRevision),
            (target.StableTrackId, reopened.Rating, snapshot.CurrentTrackRevision));
        Assert.Equal(publishedRevision, reopened.AcceptedTrackRevision);
    }

    private async Task<Guid> EnrollCompleteNativeOwnersAsync(IRequestDispatcher first, IRequestDispatcher second, Guid sourceCatalog,
        Guid receiverCatalog, string receivingRoot, CancellationToken token)
    {
        Success(await first.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        Success(await second.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        var source = Assert.IsType<DirectPeerIdentity>((await ReadAsync(first, token)).LocalIdentity);
        var both = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
        var terms = new DirectPeerTerms(library, source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
            DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, both, both);
        var offer = await ProposeAsync(first, terms, token);
        var agreement = offer.Receipt.ProposalId;
        Success(await first.SendAsync(Decision(offer.Receipt), Command(), token));
        var reviewed = await WaitProposalAsync(second, agreement, item => item.RemotelyApproved, token);
        Assert.False((await ReadAsync(second, token)).Agreements.Any(item => item.AgreementId == agreement && item.NativeReplica?.MetadataReady == true));
        Success(await second.SendAsync(Decision(reviewed), Command(), token));
        var firstAgreement = await WaitAgreementAsync(first, agreement, revoked: false, token);
        var secondAgreement = await WaitAgreementAsync(second, agreement, revoked: false, token);
        var root = Success(await second.SendAsync(new ApproveDirectPeerReceivingRoot(receivingRoot), Command(), token));
        Success(await first.SendAsync(new StartDirectPeerSync(agreement, firstAgreement.Revision, sourceCatalog,
            DirectPeerCatalogChoice.UseSourceCatalog, null), Command(), token));
        Success(await second.SendAsync(new StartDirectPeerSync(agreement, secondAgreement.Revision, receiverCatalog,
            DirectPeerCatalogChoice.CreateSeparateCatalog, root.Id), Command(), token));
        await WaitForAsync(async () => (await ReadAsync(second, token)).Agreements.FirstOrDefault(item => item.AgreementId == agreement &&
            item.NativeReplica is { LocalCatalogId: var id, MetadataReady: true, PeerConfirmed: true, TotalAudioFiles: 2, AvailableAudioFiles: 2 } &&
            id == receiverCatalog), token);
        await WaitForAsync(async () => (await ReadAsync(first, token)).Agreements.FirstOrDefault(item => item.AgreementId == agreement &&
            item.BaselinePeerConfirmed), token);
        return agreement;
    }

    private async Task DisableCompleteDiscoveryAsync(IRequestDispatcher bus, CancellationToken token)
    {
        var current = (await ReadAsync(bus, token)).Discovery;
        Assert.False(Success(await bus.SendAsync(new SetPeerDiscoveryEnabled(false, current.PreferenceRevision), Command(), token)).IsRunning);
    }

    private DesktopStartup OpenCompleteNativeDesktop(CompleteSeed seed, IDirectPeerKeyVault vault, INativeLibraryWorker worker,
        SharedFileOutput output, DesktopHostBinding? host = null) => new(seed.Settings, [], seed.Library, origin, _ => output,
        isOffline: () => host is not null, host: host, directPeerKeyVault: vault, nativeWorker: worker);

    private static async Task<CompleteSeed> SeedCompleteNativeOwnerAsync(DirectoryInfo root, Guid libraryId, Guid localCatalogId,
        INativeLibraryWorker worker, bool privateOwner, CancellationToken token)
    {
        var music = root.CreateSubdirectory("Music").FullName;
        var settings = JsonBootstrapFile.ResolveDefaults(root.FullName, music);
        var config = new JsonBootstrapFile(settings);
        Success(await config.WriteAsync(settings, (await config.ReadAsync(token)).Stamp, token));
        var stage = root.CreateSubdirectory("seed-native").FullName;
        var key = new NativeReplicaOperationKey(libraryId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var location = new NativeLibraryLocations(Path.Combine(stage, "beets.yaml"), NativeReplicaProvisioning.CatalogPath(stage, key, localCatalogId), music);
        await File.WriteAllTextAsync(location.ConfigurationPath, JsonSerializer.Serialize(new
        {
            directory = music, library = location.CatalogPath, plugins = Array.Empty<string>(),
            import = new { autotag = false, copy = true }
        }), token);
        NativeReplicaBaselineEntry[] rows = privateOwner ? [Track(CompletePrivateItem, 71, "Private item", "private.flac", null)]
            :
            [
                new(CompleteAlbum, null, new(NativeEntityKind.Album, 101, "First record", "Independent artist",
                    "First record", "Independent artist", null, null, "", 1984, 0, 0, 0, new string('A', 64), [])),
                Track(CompleteReservation, 1, "Fixture allocation", "unused/allocation.flac", null),
                Track(CompleteTrackOne, 11, CompleteOriginalTitles[0], CompletePaths[0], CompleteAlbum),
                Track(CompleteTrackTwo, 19, CompleteOriginalTitles[1], CompletePaths[1], null)
            ];
        var intent = new NativeReplicaProvisioningIntent(1, key, localCatalogId, new string('B', 64), 0, stage, location, rows);
        var seed = await RequireCompleteWorkerAsync(worker, new(NativeWorkerOperation.ProvisionReplicaBaseline, location,
            Baseline: new(intent, NativeReplicaProvisioning.ComputeDigest(intent))), token);
        var proof = Assert.IsType<NativeReplicaBaselineReadback>(seed.Baseline);
        Assert.Equal(rows.Length, proof.Records.Length);
        var inspected = await InspectCompleteStockAsync(worker, location, token);
        if (!privateOwner)
        {
            var reservation = Assert.Single(inspected.Items, row => row.Title == "Fixture allocation");
            var removal = new NativeApplyIntent(1, key with { OperationId = Guid.NewGuid() }, localCatalogId, NativeEntityKind.Item,
                CompleteReservation, reservation, null, null, 1);
            var accepted = await RequireCompleteWorkerAsync(worker, new(NativeWorkerOperation.Apply, location,
                new(removal, NativeApprovalDigest.Compute(removal))), token);
            Assert.True(accepted.Mutation?.WasRemoved);
            inspected = await InspectCompleteStockAsync(worker, location, token);
            Assert.Equal(2, inspected.Items.Length);
        }
        using var store = LiteDbDesktopPlaylistStore.Open(settings.DatabasePath, true);
        var owner = (INativeLibraryBindingStore)store;
        var binding = Success(await owner.SaveNativeLibraryBindingAsync(new(store.StoreId, libraryId, localCatalogId,
            location.ConfigurationPath, location.CatalogPath, music, inspected.Capabilities.CapabilityDigest, null, 0), 0, token));
        var mappings = proof.Records.Where(record => record.StableEntityId != CompleteReservation).Select(record => new NativeEntityKeyUpdate(
            new(libraryId, record.Kind, record.StableEntityId, localCatalogId, record.NativeKey, 1, record.IdentityDigest), null)).ToImmutableArray();
        Success(await owner.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision, mappings, token));
        if (privateOwner)
            await WriteCompleteMediaAsync(music, "private.flac", [90, 91, 92], token);
        else
            for (var index = 0; index < CompleteMedia.Length; index++)
                await WriteCompleteMediaAsync(music, CompletePaths[index], CompleteMedia[index], token);
        return new(settings, libraryId, location);

        static NativeReplicaBaselineEntry Track(Guid id, long nativeKey, string title, string path, Guid? album) =>
            new(id, album, new(NativeEntityKind.Item, nativeKey, title, "Independent artist", album is null ? string.Empty : "First record",
                album is null ? string.Empty : "Independent artist", album is null ? null : 101, path, "", album is null ? 1991 : 1984,
                1, 1, 1, new string('C', 64), []));
    }

    private static async Task<CompleteOwner> ReadCompleteOwnerAsync(BootstrapSettings settings, Guid catalog, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(settings.DatabasePath, false);
        var repository = (INativeLibraryBindingStore)store;
        var profile = Success(await store.ReadAsync(db =>
        {
            var document = db.GetCollection<BsonDocument>("native_library_bindings").FindOne(Query.EQ("LocalCatalogId", catalog));
            Assert.NotNull(document);
            return new Outcome<Guid>.Success(document["_id"].AsGuid);
        }, token));
        var scope = Assert.IsType<NativeLibraryBinding>(Success(await repository.ReadNativeLibraryBindingAsync(profile, token)));
        var keys = Success(await repository.ReadNativeEntityKeysAsync(scope.LibraryId, scope.LocalCatalogId, token));
        Assert.Equal(3, keys.Length);
        return new(scope, keys);
    }

    private static async Task<DesktopReplica> ObserveCompleteNativeCopyAsync(CompleteDirectScope scope, string device, INativeLibraryWorker worker,
        CancellationToken token)
    {
        var observed = await InspectCompleteStockAsync(worker, scope.Owner.Location, token);
        var album = Assert.Single(observed.Albums);
        var expected = scope.Owner.Key(CompleteAlbum);
        Assert.Equal(expected.NativeIdentityDigest, album.IdentityDigest);
        var availability = Success(await scope.Bus.QueryAsync(new GetTrackAvailability([.. CompleteItems]), scope.Request, token));
        return new(device, scope.Owner.Binding.MusicRoot, scope.Owner.Binding.LocalCatalogId.ToString("D"), false,
            [.. CompleteItems.Select(track =>
            {
                var key = scope.Owner.Key(track);
                var row = Assert.Single(observed.Items, item => item.NativeKey == key.NativeKey);
                Assert.Equal(key.NativeIdentityDigest, row.IdentityDigest);
                var path = Assert.IsType<string>(row.RelativeAudioPath);
                return new NativeTrack(CompleteTrackLabel(track), checked((int)row.NativeKey), path,
                    Fingerprint(LocalMediaPath(scope.Owner.Binding.MusicRoot, path)), row.Title, checked((int?)row.AlbumNativeKey));
            })],
            [new("album-1", checked((int)album.NativeKey), album.Title, album.Artist, album.Year)],
            [.. CompleteItems.Where(track => availability.Tracks[track] == TrackAvailability.Downloaded).Select(CompleteTrackLabel)]);
    }

    private static DesktopReplica ExpectedCopy(string device, string music, CompleteOwner owner) =>
        new(device, music, owner.Binding.LocalCatalogId.ToString("D"), true,
            [.. CompleteItems.Select((track, index) => new NativeTrack(CompleteTrackLabel(track), checked((int)owner.Key(track).NativeKey),
                CompletePaths[index], Digest(CompleteMedia[index]), CompleteOriginalTitles[index],
                index == 0 ? checked((int)owner.Key(CompleteAlbum).NativeKey) : null))],
            [new("album-1", checked((int)owner.Key(CompleteAlbum).NativeKey), "First record", "Independent artist", 1984)], ["track-1", "track-2"]);

    private static async Task<RecordedPlay> PlayCompleteNativeAsync(CompleteDirectScope scope, PlaylistVersion queue, Guid track, CancellationToken token)
    {
        var loaded = await scope.Bus.SendAsync(new LoadPlaylistQueue(scope.Session, queue.PlaylistId, queue.Revision), scope.Command(), token);
        Assert.True(loaded is Outcome<PlaybackState>.Success, $"The selected Direct queue could not load: {loaded}");
        var entries = Success(loaded).Queue.Entries;
        var published = Success(await scope.Bus.QueryAsync(new GetPublishedPlaylist(queue.PlaylistId), scope.Request, token));
        Assert.Equal(queue, published.Version);
        Assert.Equal(published.Entries.Select(item => (item.EntryId, item.TrackId, item.AlbumContextId)),
            entries.Select(item => (item.EntryId, item.TrackId, item.AlbumContextId)));
        Assert.Equal(new Guid?[] { CompleteAlbum, null }, entries.Select(item => item.AlbumContextId));
        var entry = Assert.Single(entries, item => item.TrackId == track);
        var outcome = await scope.Bus.SendAsync(new PlayQueueEntry(scope.Session, entry.EntryId), scope.Command(), token);
        Assert.True(outcome is Outcome<PlaybackState>.Success, $"The verified Direct queue entry could not play: {outcome}");
        var playing = Success(outcome);
        Assert.Equal(track, playing.ActiveTrackId);
        Assert.Equal(TransportStatus.Playing, playing.Status);
        return Assert.Single(Success(await scope.Bus.QueryAsync(new GetListeningHistory(10), scope.Request, token)), item => item.TrackId == track);
    }

    private static async Task<(bool Accepted, bool UnapprovedDenied, Guid Operation)> ApproveCompleteTitleAsync(CompleteDirectScope scope, Guid item, string title,
        INativeLibraryWorker worker, bool checkUnapproved, CancellationToken token)
    {
        var bus = scope.Bus;
        var current = Success(await bus.QueryAsync(new GetTrackTags(item), scope.Request, token));
        var mode = Success(await bus.QueryAsync(new GetLibraryBatchMode(), scope.Request, token));
        Success(await bus.SendAsync(new SetLibraryBatchMode(true, mode.Revision), scope.Command(), token));
        var staged = Success(await bus.SendAsync(new EditTrackTags(item, ImmutableDictionary<string, string?>.Empty.Add("title", title),
            current.CatalogRevision), scope.Command(), token));
        Assert.NotNull(staged.LocalBatch);
        var review = Success(await bus.QueryAsync(new GetLibraryBatchReview(), scope.Request, token));
        var intent = Assert.IsType<LibraryBatchChange.NativeMetadata>(Assert.Single(review.Entries).Change).Intent;
        var denied = false;
        if (checkUnapproved)
        {
            var invalid = await bus.SendAsync(new CommitLibraryBatch(new(review.Version, Guid.NewGuid())), scope.Command(), token);
            var before = await InspectCompleteStockAsync(worker, scope.Owner.Location, token);
            denied = invalid is not Outcome<LibraryBatchCommitReceipt>.Success &&
                Assert.Single(before.Items, row => row.NativeKey == scope.Owner.Key(item).NativeKey).Title == current.Tags["title"];
        }
        var approval = new CommitLibraryBatch(new(review.Version, Assert.IsType<Guid>(review.ReviewId)));
        var result = await bus.SendAsync(approval, scope.Command(), token);
        var observed = await InspectCompleteStockAsync(worker, scope.Owner.Location, token);
        var applied = Assert.Single(observed.Items, row => row.NativeKey == scope.Owner.Key(item).NativeKey);
        var after = Success(await bus.QueryAsync(new GetLibraryBatchMode(), scope.Request, token));
        Success(await bus.SendAsync(new SetLibraryBatchMode(false, after.Revision), scope.Command(), token));
        return (result is Outcome<LibraryBatchCommitReceipt>.Success && applied.Title == title, denied, intent.Key.OperationId);
    }

    private static async Task<CompletePlaylist> SaveCompletePlaylistAsync(IRequestDispatcher bus, RequestContext context, Guid session,
        ImmutableArray<Guid> tracks, ImmutableArray<Guid?> albums, string name, CancellationToken token, Guid? operation = null)
    {
        var staged = await bus.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.QueueSnapshot(session, 1, tracks)
            { AlbumContexts = albums }), new(context, Guid.NewGuid()), token);
        Assert.True(staged is Outcome<PlaylistDraft>.Success, $"The selected Direct playlist draft could not be created: {staged}");
        var draft = Success(staged);
        Assert.Equal(tracks.Length, draft.Entries.Select(row => row.EntryId).Distinct().Count());
        Assert.Equal(tracks, draft.Entries.Select(row => row.TrackId));
        Assert.Equal(albums, draft.Entries.Select(row => row.AlbumContextId));
        var saved = await bus.SendAsync(new SavePlaylist(draft.DraftId, name, draft.Revision, null), new(context, operation ?? Guid.NewGuid()), token);
        Assert.True(saved is Outcome<PlaylistSavedReceipt>.Success, $"The selected Direct playlist could not be published: {saved}");
        var receipt = Success(saved);
        return new(receipt, draft.Entries);
    }

    private async Task<CompleteReceipt> RejoinAndObserveCompleteEffectsAsync(CompleteDirectScope first, CompleteDirectScope second,
        RecordedPlay firstPlay, RecordedPlay secondPlay, CompletePlaylist playlist, INativeLibraryWorker worker, CancellationToken token)
    {
        foreach (var scope in new[] { first, second })
        {
            var discovery = (await ReadAsync(scope.Bus, token)).Discovery;
            Success(await scope.Bus.SendAsync(new SetPeerDiscoveryEnabled(true, discovery.PreferenceRevision), Command(), token));
        }
        return await WaitForAsync(async () =>
        {
            var firstTitles = await ReadCompleteTitlesAsync(first.Owner, worker, token);
            var secondTitles = await ReadCompleteTitlesAsync(second.Owner, worker, token);
            if (!firstTitles.SequenceEqual(CompleteAcceptedTitles) || !secondTitles.SequenceEqual(CompleteAcceptedTitles))
                return null;
            if (await first.Bus.QueryAsync(new GetPublishedPlaylist(playlist.Receipt.PlaylistId), first.Request, token)
                    is not Outcome<PublishedPlaylist>.Success { Value: var delivered } ||
                await second.Bus.QueryAsync(new GetFavorite(CompleteTrackOne), second.Request, token)
                    is not Outcome<FavoriteState>.Success { Value.IsFavorite: true })
                return null;
            var firstHistory = Success(await first.Bus.QueryAsync(new GetListeningHistory(10), first.Request, token));
            var secondHistory = Success(await second.Bus.QueryAsync(new GetListeningHistory(10), second.Request, token));
            if (!firstHistory.Any(play => play.PlayId == secondPlay.PlayId && play.TrackId == CompleteTrackTwo) ||
                !secondHistory.Any(play => play.PlayId == firstPlay.PlayId && play.TrackId == CompleteTrackOne))
                return null;
            Assert.Equal(playlist.Entries.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)),
                delivered.Entries.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)));
            Assert.Equal(playlist.Receipt.Revision, delivered.Version.Revision);
            return new CompleteReceipt(firstTitles, secondTitles, string.Join(",", delivered.Entries.Select(entry => CompleteTrackLabel(entry.TrackId))),
                CompleteTrackLabel(CompleteTrackOne), CompleteTrackLabel(secondPlay.TrackId));
        }, token);
    }

    private static async Task<string> ReadCompleteAuthoredTitleAsync(BootstrapSettings settings, CompleteOwner owner, Guid agreement,
        Guid author, Guid recipient, Guid item, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(settings.DatabasePath, false);
        var outbox = (INativeEditOutbox)store;
        var head = Success(await outbox.ReadNativeEditDeliveryPositionAsync(owner.Binding.LibraryId, agreement, author, token));
        Assert.Equal(1L, head);
        var edition = Assert.IsType<NativeEditDelivery>(Success(await outbox.ReadNativeEditDeliveryAsync(owner.Binding.LibraryId,
            agreement, author, recipient, head, token)));
        Assert.Equal((owner.Binding.LocalCatalogId, item), (edition.Approval.Intent.LocalCatalogId, edition.Approval.Intent.StableEntityId));
        return Assert.IsType<NativeEntityRecord>(edition.Readback.Record).Title;
    }

    private static async Task<string[]> ReadCompleteTitlesAsync(CompleteOwner owner, INativeLibraryWorker worker, CancellationToken token)
    {
        var stock = await InspectCompleteStockAsync(worker, owner.Location, token);
        return [.. CompleteItems.Select(id => Assert.Single(stock.Items, item => item.NativeKey == owner.Key(id).NativeKey).Title)];
    }

    private static async Task<NativeCatalogInspection> InspectCompleteStockAsync(INativeLibraryWorker worker, NativeLibraryLocations location,
        CancellationToken token) => Assert.IsType<NativeCatalogInspection>((await RequireCompleteWorkerAsync(worker,
            new(NativeWorkerOperation.Inspect, location), token)).Inspection);

    private static async Task<NativeWorkerReply> RequireCompleteWorkerAsync(INativeLibraryWorker worker, NativeWorkerRequest request,
        CancellationToken token)
    {
        var reply = await worker.ExecuteAsync(request, token);
        Assert.True(reply.Status == NativeWorkerStatus.Success, reply.Code);
        return reply;
    }

    private static async Task WriteCompleteMediaAsync(string root, string relative, byte[] bytes, CancellationToken token)
    {
        var path = LocalMediaPath(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes, token);
    }

    private static int CountCompleteShadowRows(BootstrapSettings settings)
    {
        using var db = new LiteDatabase(settings.DatabasePath);
        return db.GetCollection<BsonDocument>("catalog_tracks").Count();
    }

    /// <summary>Verifies the exact Direct replica binding, signed agreement and local owner after closing both Desktop copies.</summary>
    private static void AssertPersistedDirectNativeAgreement(BootstrapSettings settings, Guid agreement, NativeLibraryBinding expected, Guid peer)
    {
        using var db = new LiteDatabase(settings.DatabasePath);
        var key = new BsonDocument { ["LibraryId"] = expected.LibraryId, ["AgreementId"] = agreement };
        var replica = Assert.IsType<BsonDocument>(db.GetCollection<BsonDocument>("native_replica_bindings").FindById(key));
        Assert.Equal(new[] { "LibraryId", "AgreementId" }, replica["_id"].AsDocument.Keys);
        Assert.Equal((expected.LibraryId, agreement), (replica["_id"].AsDocument["LibraryId"].AsGuid, replica["_id"].AsDocument["AgreementId"].AsGuid));
        Assert.Equal((expected.LocalCatalogId, peer, "Direct", "Active"),
            (replica["LocalCatalogId"].AsGuid, replica["PeerInstanceId"].AsGuid, replica["Transport"].AsString, replica["State"].AsString));
        var direct = Assert.IsType<BsonDocument>(db.GetCollection<BsonDocument>("direct_peer_agreements").FindById(replica["_id"].AsDocument["AgreementId"]));
        Assert.Equal(expected.LibraryId, direct["LibraryId"].AsGuid);
        Assert.Contains(peer, new[] { direct["InitiatorId"].AsGuid, direct["ResponderId"].AsGuid });
        Assert.True(replica["ApprovalRevision"].IsInt64);
        Assert.Equal(direct["Revision"].AsInt64, replica["ApprovalRevision"].AsInt64);
        Assert.Equal(direct["ScopeDigest"].AsString, replica["ApprovedScopeDigest"].AsString);
        var binding = Assert.Single(db.GetCollection<BsonDocument>("native_library_bindings").FindAll(), row =>
            row["LibraryId"].Equals(key["LibraryId"]) && row["LocalCatalogId"].Equals(replica["LocalCatalogId"]));
        Assert.Equal(expected.ProfileId, binding["_id"].AsGuid);
    }

    /// <summary>Reads the shared draft in its original Direct agreement, without accepting its private or foreign key.</summary>
    private static void AssertPersistedDirectPlaylistDraft(BootstrapSettings settings, Guid agreement, NativeLibraryBinding binding, CompletePlaylist saved)
    {
        using var db = new LiteDatabase(settings.DatabasePath);
        var drafts = db.GetCollection<BsonDocument>("playlist_drafts");
        var draft = Assert.IsType<BsonDocument>(drafts.FindById($"direct/{agreement:N}/{saved.Receipt.DraftId:N}"));
        Assert.Equal((binding.LibraryId, binding.LocalCatalogId, saved.Receipt.PlaylistId, saved.Receipt.Revision, saved.Receipt.DraftRevision),
            (draft["LibraryId"].AsGuid, draft["LocalCatalogId"].AsGuid, draft["PlaylistId"].AsGuid, draft["ExpectedHostRevision"].AsInt64,
                (long?)draft["DraftRevision"].AsInt64));
        Assert.Equal(saved.Entries.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)),
            draft["Entries"].AsArray.Select(value => (value.AsDocument["EntryId"].AsGuid, value.AsDocument["TrackId"].AsGuid,
                value.AsDocument.ContainsKey("AlbumContextId") ? (Guid?)value.AsDocument["AlbumContextId"].AsGuid : null)));
        Assert.Null(drafts.FindById(saved.Receipt.DraftId));
        Assert.Null(drafts.FindById($"direct/{Guid.NewGuid():N}/{saved.Receipt.DraftId:N}"));
    }

    private static string CompleteTrackLabel(Guid track) => track == CompleteTrackOne ? "track-1"
        : track == CompleteTrackTwo ? "track-2" : throw new InvalidDataException("The selected Item is outside the fixture.");
    private static string LocalMediaPath(string root, string relative) => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    private static string Fingerprint(string path) => Digest(File.ReadAllBytes(path));

    private sealed record CompleteSeed(BootstrapSettings Settings, Guid Library, NativeLibraryLocations Location);
    private sealed record CompleteOwner(NativeLibraryBinding Binding, ImmutableArray<NativeEntityKey> Keys)
    {
        internal NativeEntityKey Key(Guid entity) => Assert.Single(Keys, key => key.StableEntityId == entity);
        internal NativeLibraryLocations Location => new(Binding.ConfigPath, Binding.CatalogPath, Binding.MusicRoot);
    }
    private sealed record CompleteDirectScope(IRequestDispatcher Bus, RequestContext Request, Guid Session, CompleteOwner Owner)
    {
        internal CommandContext Command() => new(Request, Guid.NewGuid());
    }
    private sealed record CompletePlaylist(PlaylistSavedReceipt Receipt, ImmutableArray<PlaylistEntry> Entries);
    private sealed record CompleteReceipt(string[] FirstTitles, string[] SecondTitles, string Playlist, string Favorite, string History);

    private sealed class OfflineHostProbe : HttpMessageHandler
    {
        private int requests;
        internal int Requests => Volatile.Read(ref requests);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    private sealed class OfflineHostCredentials : IRegisteredHostTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid library, Guid instance, CancellationToken token) => ValueTask.FromResult<string?>(null);
    }
}
