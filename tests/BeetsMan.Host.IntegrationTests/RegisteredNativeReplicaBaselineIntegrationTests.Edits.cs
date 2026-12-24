using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Reads a held Host metadata conflict only for the original approved author and snapshot.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind retains the conflicting Host values and leaves both the publication and author cursors unchanged.</remarks>
    [Fact]
    public async Task RegisteredNativeEditHostConflictReopensForOriginalAuthorOnly()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-registered-native-edit-conflict-");
        try
        {
            var files = Prepare(root.FullName);
            var inspected = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var owner = new RegisteredMetadataOwner(inspected.Inspection!);
            var original = owner.Item;
            var catalog = Guid.NewGuid();
            var position = 1L;
            var operation = Guid.NewGuid();
            var key = new NativeReplicaOperationKey(Library, Agreement, Desktop, operation);
            var authorIntent = new NativeApplyIntent(1, key, catalog, NativeEntityKind.Item, StableItem, original,
                original with { Title = "Author reviewed title" }, null, 41);
            var approved = new NativeApprovedOperation(authorIntent, NativeApprovalDigest.Compute(authorIntent));
            var authorReadback = new NativeMutationReadback(original.NativeKey, original.Kind, authorIntent.Accepted, false,
                key, approved.ApprovedIntentDigest);
            RegisteredNativeEditAccess access;
            using (var store = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock()))
            {
                var enrollment = await ApproveRegisteredMetadataAsync(store, Desktop, Agreement, token);
                var capture = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, owner, store);
                var manifest = Result(await capture.ReadAsync(Library, Snapshot, Caller, Read(enrollment, 0), token));
                access = new(new(Library, Agreement, enrollment.AgreementRevision, enrollment.ScopeDigest), Snapshot,
                    catalog, manifest.StartingCheckpoint, manifest.ManifestDigest, new string('D', 64));
                owner.ObserveCompetingTitle("Unrelated Host change");
                var edits = new HostRegisteredNativeEdits(Library, files.Locations, owner, store);
                var submitted = new SubmitRegisteredNativeEdit(access, new(1, position, approved, authorReadback, 42, StableAlbum, StableAlbum));
                var rejected = Assert.IsType<HostOutcome<RegisteredNativeEditReceipt>.Rejected>(
                    await edits.SubmitAsync(Library, Caller, submitted, token));
                Assert.Equal("registered-native-edit-conflict-held", rejected.Code);
                Assert.True(rejected.Conflict);
                Assert.Equal(0, owner.Writes);
            }
            using (var store = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock()))
            {
                var edits = new HostRegisteredNativeEdits(Library, files.Locations, owner, store);
                var ask = new ReadRegisteredNativeEditConflict(access, operation, position, approved.ApprovedIntentDigest);
                var conflict = Assert.IsType<RegisteredNativeEditConflict>(Result(await edits.ReadConflictAsync(Library, Caller, ask, token)).Conflict);
                Assert.Equal((position, StableItem, "Author reviewed title", "Unrelated Host change"),
                    (conflict.Position, conflict.StableEntityId, conflict.Approved!.Title, conflict.ObservedNative.Record!.Title));
                var reopened = Assert.IsType<RegisteredNativeEditConflict>(Result(await edits.ReadConflictAsync(Library, Caller, ask, token)).Conflict);
                Assert.Equal((conflict.ConflictId, conflict.OriginalApprovalDigest, conflict.ObservedNative.Record!.Title),
                    (reopened.ConflictId, reopened.OriginalApprovalDigest, reopened.ObservedNative.Record!.Title));
                Assert.IsType<HostOutcome<RegisteredNativeEditConflictReadback>.Forbidden>(
                    await edits.ReadConflictAsync(Library, new(Library, OtherDesktop), ask, token));
                Assert.IsType<HostOutcome<RegisteredNativeEditConflictReadback>.Rejected>(
                    await edits.ReadConflictAsync(Library, Caller, ask with { OriginalApprovalDigest = new string('A', 64) }, token));
                var page = Result(await edits.ReadAsync(Library, Caller, new(access, 43), token));
                Assert.Equal((43L, 43L), (page.ThroughPosition, page.HeadPosition));
                Assert.Null(page.Native);
                Assert.Equal(0, owner.Writes);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Binds reviewed native edits to the actual Registered Host HTTPS feed and independent writable Desktop owner after full baselines.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind covers ordered ordinary/native positions, an interrupted author response and peer no-echo.</remarks>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task RegisteredNativeEditsReconcileBothDesktopOwnersAndRecoverLostHostReceipt(bool competingReceiver, bool remove, bool independentlyAbsent)
    {
        var token = TestContext.Current.CancellationToken;
        var heldOnRecipient = competingReceiver || independentlyAbsent;
        var directory = Directory.CreateTempSubdirectory("beets-registered-native-edit-");
        try
        {
            var root = directory.FullName;
            var files = Prepare(root);
            var stock = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var source = new RegisteredMetadataOwner(stock.Inspection!);
            var author = new RegisteredMetadataOwner(nativeKeyStart: 200);
            var recipient = new RegisteredMetadataOwner(nativeKeyStart: 400);
            var authorFiles = RegisteredDesktopFiles.Create(root, Desktop);
            var recipientFiles = RegisteredDesktopFiles.Create(root, OtherDesktop);

            var host = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock());
            Guid recipientAgreement;
            Guid editOperation;
            try
            {
                var sourceAccess = await ApproveRegisteredMetadataAsync(host, Desktop, Agreement, token);
                var targetAccess = await ApproveRegisteredMetadataAsync(host, OtherDesktop, Guid.NewGuid(), token);
                recipientAgreement = targetAccess.Terms.AgreementId;
                using var certificate = LoopbackHttpsFixture.CreateCertificate();
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
                var capture = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, source, host);
                builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
                builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(host);
                builder.Services.AddSingleton(capture);
                builder.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, capture, host));
                builder.Services.AddSingleton(new HostRegisteredNativeEdits(Library, files.Locations, source, host));
                await using var web = builder.Build();
                web.MapNativeReplicaEnrollment();
                web.MapRegisteredNativeBaseline();
                web.MapRegisteredNativeEdits();
                await web.StartAsync(token);
                var endpoint = new Uri(web.Urls.Single());
                using var authorClient = new HttpClient(new LoseFirstRegisteredMetadataReply(LoopbackHttpsFixture.CreateClientHandler(certificate)));
                using var recipientClient = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
                var authorConnection = new HttpRegisteredNativeEditsHost(authorClient, endpoint, Library, Desktop, new MetadataToken(Desktop));
                var recipientConnection = new HttpRegisteredNativeEditsHost(recipientClient, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));

                await InstallRegisteredMetadataBaselineAsync(authorFiles, author, authorClient, endpoint, sourceAccess, token);
                await InstallRegisteredMetadataBaselineAsync(recipientFiles, recipient, recipientClient, endpoint, targetAccess, token);
                Assert.Equal((31L, 201L, 401L), (source.Item.NativeKey, author.Item.NativeKey, recipient.Item.NativeKey));
                var sourceAudio = Path.Combine(files.Locations.MusicRoot, "Album", "track-1.flac");
                var authorAudio = Path.Combine(authorFiles.Music, "Album", "track-1.flac");
                var recipientAudio = Path.Combine(recipientFiles.Music, "Album", "track-1.flac");
                var expectedAudio = await File.ReadAllBytesAsync(sourceAudio, token);
                Directory.CreateDirectory(Path.GetDirectoryName(authorAudio)!);
                Directory.CreateDirectory(Path.GetDirectoryName(recipientAudio)!);
                await File.WriteAllBytesAsync(authorAudio, expectedAudio, token);
                await File.WriteAllBytesAsync(recipientAudio, expectedAudio, token);
                var ordinary = Result(await new HostPlaylistWriter(host).SaveAsync(Library, Caller, new(Desktop, Guid.NewGuid(),
                    new(PlaylistSaveSourceKind.Draft, Guid.NewGuid()), SavedPlaylist, 21, "Ordinary feed position", [new(Guid.NewGuid(), StableItem, StableAlbum)]), token));
                Assert.Equal(44, ordinary.FeedRevision);

                var revision = Guid.NewGuid();
                editOperation = revision;
                SubmitRegisteredNativeEdit original;
                using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
                {
                    var scope = DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token))!;
                    Assert.Equal(43L, scope.Position);
                    await ApproveRegisteredMetadataEditAsync(desktop, author, scope, revision, token, remove);
                    original = new(scope.Access, Assert.IsType<RegisteredNativeAuthorEdit>(DesktopAccepted(await desktop.ReadRegisteredNativeEditOutboundAsync(scope, token))));
                    Assert.Equal(!remove, author.HasItem);
                    if (remove)
                    {
                        Assert.True(original.Edit.Readback.WasRemoved);
                        Assert.Null(original.Edit.Readback.Record);
                        Assert.Null(original.Edit.Approval.Intent.FileEffect);
                        var changedProof = original with { Edit = original.Edit with
                            { Readback = original.Edit.Readback with { OwningApprovalDigest = new string('E', 64) } } };
                        Assert.IsType<Outcome<RegisteredNativeEditReceipt>.Invalid>(await authorConnection.SubmitAsync(changedProof, token));
                        var fileIntent = original.Edit.Approval.Intent with
                        {
                            FileEffect = new(Guid.NewGuid(), "Album/track-1.flac", new string('C', 64), new string('D', 64), 1)
                        };
                        var fileDigest = NativeApprovalDigest.Compute(fileIntent);
                        var withFile = original with { Edit = original.Edit with { Approval = new(fileIntent, fileDigest),
                            Readback = original.Edit.Readback with { OwningApprovalDigest = fileDigest } } };
                        Assert.IsType<Outcome<RegisteredNativeEditReceipt>.Invalid>(await authorConnection.SubmitAsync(withFile, token));
                        Assert.Equal(0, source.Writes);
                    }
                    var endpointWithForeignIdentity = new HttpRegisteredNativeEditsHost(recipientClient, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
                    Assert.IsType<Outcome<RegisteredNativeEditPage>.Invalid>(await endpointWithForeignIdentity.ReadAsync(new(original.Access, 43), token));
                    Assert.IsType<Outcome<RegisteredNativeEditPage>.Conflict>(await authorConnection.ReadAsync(
                        new(original.Access with { ManifestDigest = new string('0', 64) }, 43), token));
                    var disconnected = await CatchUpRegisteredAsync(desktop, author, authorConnection, Desktop, token);
                    Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.DependencyFailure>(disconnected);
                    var stillPending = DesktopAccepted(await ((INativeEditOutbox)desktop).ReadNativeEditDeliveryAsync(Library, Agreement, Desktop, Operator, 1, token));
                    Assert.Null(stillPending!.AcknowledgedNativeRevision);
                    Assert.Equal(!remove, source.HasItem);
                    if (!remove)
                        Assert.Equal("Reconciled native title", source.Item.Title);
                    Assert.Equal(1, source.Writes);
                }

                using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
                using (var receiver = LiteDbDesktopPlaylistStore.Open(recipientFiles.Store, false))
                {
                    var receipt = DesktopAccepted(await authorConnection.SubmitAsync(original, token));
                    Assert.Equal((revision, 1L, 45L, 42L), (receipt.OperationId, receipt.AuthorPosition, receipt.HostPosition, receipt.HostNativeRevision));
                    Assert.Equal(receipt, DesktopAccepted(await authorConnection.SubmitAsync(original, token)));
                    var sourceProgress = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(desktop, author, authorConnection, Desktop, token)));
                    Assert.Equal((45L, 45L), (sourceProgress.State.Cursor, sourceProgress.LatestHostPosition));
                    if (competingReceiver)
                        recipient.ObserveCompetingTitle("Locally competing title");
                    if (independentlyAbsent)
                        recipient.ObserveUnattributedItemRemoval();
                    var reception = await CatchUpRegisteredAsync(receiver, recipient, recipientConnection, OtherDesktop, token);
                    if (heldOnRecipient)
                    {
                        var held = Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.Conflict>(reception);
                        Assert.Equal("registered-native-edit-conflict-held", held.Code);
                        Assert.Equal(44L, held.ActualRevision);
                        var restarted = Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.Conflict>(
                            await CatchUpRegisteredAsync(receiver, recipient, recipientConnection, OtherDesktop, token));
                        Assert.Equal(held, restarted);
                    }
                    else
                    {
                        var targetProgress = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(reception));
                        Assert.Equal((45L, 45L), (targetProgress.State.Cursor, targetProgress.LatestHostPosition));
                    }
                    var targetScope = DesktopAccepted(await receiver.ReadRegisteredNativeEditAuthorityAsync(Library, OtherDesktop, token))!;
                    Assert.Null(DesktopAccepted(await receiver.ReadRegisteredNativeEditOutboundAsync(targetScope, token)));
                    var review = new RegisteredNativeMetadataConflictHandlers(Library, OtherDesktop,
                        new RegisteredNativeMetadataReconciler(Library, OtherDesktop, receiver, recipientConnection, recipient))
                        .Register(new RequestDispatcher.Builder()).Build();
                    var evidence = DesktopAccepted(await review.QueryAsync(new GetRegisteredNativeMetadataConflicts(Library, OtherDesktop),
                        new RequestContext(Guid.NewGuid(), OtherDesktop), token));
                    Assert.IsType<Outcome<RegisteredNativeMetadataConflicts>.Invalid>(await review.QueryAsync(
                        new GetRegisteredNativeMetadataConflicts(Library, Desktop), new RequestContext(Guid.NewGuid(), Desktop), token));
                    if (heldOnRecipient)
                    {
                        var held = Assert.Single(evidence.Local);
                        Assert.Equal(45L, held.Position);
                        Assert.Equal(original.Edit.Approval.ApprovedIntentDigest, held.OriginalApprovalDigest);
                        if (independentlyAbsent)
                        {
                            Assert.Null(held.Approved);
                            Assert.Null(held.ObservedNative.Record);
                            Assert.True(held.ObservedNative.WasRemoved);
                            Assert.Null(held.ObservedNative.OwningOperation);
                            Assert.Null(held.ObservedNative.OwningApprovalDigest);
                        }
                        else
                            Assert.Equal(("Reconciled native title", "Locally competing title"), (held.Approved!.Title, held.ObservedNative.Record!.Title));
                    }
                    else
                        Assert.Empty(evidence.Local);
                    var conflictRequest = new ReadRegisteredNativeEditConflict(original.Access, revision, 1, original.Edit.Approval.ApprovedIntentDigest);
                    Assert.Null(DesktopAccepted(await authorConnection.ReadConflictAsync(conflictRequest, token)).Conflict);
                    Assert.IsType<Outcome<RegisteredNativeEditConflictReadback>.Invalid>(await recipientConnection.ReadConflictAsync(conflictRequest, token));
                    var authorDelivery = DesktopAccepted(await ((INativeEditOutbox)desktop).ReadNativeEditDeliveryAsync(Library, Agreement, Desktop, Operator, 1, token));
                    Assert.Equal(receipt.HostNativeRevision, authorDelivery!.AcknowledgedNativeRevision);
                    Assert.Equal((1, 1, heldOnRecipient ? 0 : 1), (source.Writes, author.Writes, recipient.Writes));
                    Assert.Equal(!remove, recipient.HasItem);
                    if (remove)
                    {
                        var assigned = Assert.IsType<NativeEntityKey>(DesktopAccepted(await ((INativeLibraryBindingStore)receiver).ReadNativeEntityKeyAsync(
                            Library, targetScope.Binding.LocalCatalogId, NativeEntityKind.Item, StableItem, token)));
                        Assert.Equal((401L, independentlyAbsent ? 41L : 42L), (assigned.NativeKey, assigned.LastObservedRevision));
                        Assert.Equal(expectedAudio, await File.ReadAllBytesAsync(sourceAudio, token));
                        Assert.Equal(expectedAudio, await File.ReadAllBytesAsync(authorAudio, token));
                        Assert.Equal(expectedAudio, await File.ReadAllBytesAsync(recipientAudio, token));
                    }
                    else
                    {
                        Assert.Equal(competingReceiver ? "Locally competing title" : "Reconciled native title", recipient.Item.Title);
                        Assert.Equal(400L, recipient.Item.AlbumNativeKey);
                        Assert.Equal(401L, recipient.Item.NativeKey);
                    }

                    var changed = original with { Edit = original.Edit with { Position = 2 } };
                    Assert.IsType<Outcome<RegisteredNativeEditReceipt>.Conflict>(await authorConnection.SubmitAsync(changed, token));
                    Assert.Equal(1, source.Writes);
                    Assert.Equal(45L, DesktopAccepted(await recipientConnection.ReadAsync(new(targetScope.Access, 44), token)).Native!.Receipt.HostPosition);
                    Assert.IsType<HostOutcome<CatalogFeedPage>.Unavailable>(await ((IHostCatalogReplication)host).ReadCatalogChangesAsync(Library, Caller, 44, null, 1, token));
                    if (!heldOnRecipient)
                    {
                        if (!remove)
                            source.ObserveUnattributedItemRemoval();
                        await VerifyRetiredPlaylistBaselineAsync(root, host, capture, recipientClient, endpoint, remove, token);
                    }
                }
            }
            finally { host.Dispose(); }

            using var persisted = new LiteDatabase(recipientFiles.Store);
            var pending = persisted.GetCollection<BsonDocument>("pending_operations").FindAll();
            var originalReceipt = Assert.Single(pending, row => row["CommandType"].AsString == "RegisteredNativeEdit");
            Assert.Equal(heldOnRecipient ? "Admitted" : "Accepted", originalReceipt["State"].AsString);
            Assert.Equal(45L, originalReceipt["Payload"].AsDocument["HostPosition"].AsInt64);
            var journal = Assert.Single(persisted.GetCollection<BsonDocument>("native_apply_journal").FindAll());
            Assert.Equal(heldOnRecipient ? "Conflict" : "Applied", journal["State"].AsString);
            VerifyRegisteredCheckpointApplyTarget(persisted, recipientAgreement, editOperation, heldOnRecipient);
            if (!remove)
            {
                using var published = new LiteDatabase(files.Database);
                VerifyRegisteredApplyTargets(published, "Host", Agreement, editOperation, "Applied");
                VerifyRegisteredApplyTargets(persisted, "Desktop", recipientAgreement, editOperation, heldOnRecipient ? "Conflict" : "Applied");
            }
            var conflicts = persisted.GetCollection<BsonDocument>("native_edit_conflicts").FindAll().ToArray();
            if (competingReceiver)
                Assert.Equal("Locally competing title", Assert.Single(conflicts)["ObservedNative"].AsDocument["Record"].AsDocument["Title"].AsString);
            else if (independentlyAbsent)
                Assert.True(Assert.Single(conflicts)["ObservedNative"].AsDocument["WasRemoved"].AsBoolean);
            else
                Assert.Empty(conflicts);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Captures the approved deletion into a fresh enrollment and rejects unproved stock absence.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume retains exact saved playlist occurrences without new native keys, ratings or audio.</remarks>
    private static async Task VerifyRetiredPlaylistBaselineAsync(string root, LiteDbHostPlaylistStore host, HostNativeReplicaBaseline capture,
        HttpClient client, Uri endpoint, bool approvedRemoval, CancellationToken token)
    {
        var approval = await ApproveRegisteredMetadataAsync(host, OtherDesktop, Guid.NewGuid(), token);
        var snapshot = Guid.NewGuid();
        var caller = new AuthenticatedHostInstance(Library, OtherDesktop);
        var access = new NativeReplicaEnrollmentAccess(Library, approval.Terms.AgreementId, approval.AgreementRevision, approval.ScopeDigest);
        Result(await capture.ReadAsync(Library, snapshot, caller, Read(approval, 0), token));
        var manifest = Result(await capture.ReadPinnedManifestAsync(access, snapshot, caller, token));
        Assert.Equal(45, manifest.StartingCheckpoint);
        Assert.DoesNotContain(manifest.Records, entry => entry.StableEntityId == StableItem);
        if (!approvedRemoval)
        {
            Assert.Null(manifest.RetiredItemIds);
            Assert.DoesNotContain(manifest.ListenerRecords, entry => entry.Change.RecordId == SavedPlaylist);
            using var legacyJson = JsonDocument.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest,
                NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest));
            Assert.False(legacyJson.RootElement.TryGetProperty(nameof(NativeReplicaBaselineManifest.RetiredItemIds), out _));
            return;
        }

        Assert.Equal(new[] { StableItem }, manifest.RetiredItemIds);
        var saved = Assert.IsType<ReplicaPlaylist>(Assert.Single(manifest.ListenerRecords, entry => entry.Change.RecordId == SavedPlaylist).Change.Entity);
        var retained = Assert.Single(saved.Entries);
        Assert.Equal((StableItem, (Guid?)StableAlbum), (retained.TrackId, retained.AlbumContextId));
        Assert.DoesNotContain(manifest.ListenerRecords, entry => entry.Change.RecordId == StableItem);
        Assert.False(NativeReplicaBaselineProtocol.IsValid(manifest with { RetiredItemIds = null }));
        Assert.False(NativeReplicaBaselineProtocol.IsValid(manifest with { RetiredItemIds = [StableItem, StableItem] }));
        Assert.False(NativeReplicaBaselineProtocol.IsValid(manifest with { RetiredItemIds = [Guid.Empty] }));
        Assert.False(NativeReplicaBaselineProtocol.IsValid(manifest with { RetiredItemIds = [Guid.NewGuid()] }));
        Assert.False(NativeReplicaBaselineProtocol.IsValid(manifest with { ListenerRecords = [.. manifest.ListenerRecords,
            new(45, new(CatalogEntityKind.TrackRating, CatalogEntityOperation.Upsert, StableItem, new ReplicaNativeTrackRating(new(5, 45))))] }));

        var fresh = RegisteredDesktopFiles.Create(Path.Combine(root, "after-catalog-only-removal"), OtherDesktop);
        var worker = new RegisteredMetadataOwner(nativeKeyStart: 800);
        await InstallRegisteredMetadataBaselineAsync(fresh, worker, client, endpoint, approval, token, expectedStartingCheckpoint: 45);
        using var desktop = LiteDbDesktopPlaylistStore.Open(fresh.Store, false);
        var (_, selected, playlists) = await OpenRegisteredPlaylistRoutes(desktop, OtherDesktop, Guid.NewGuid(), worker, token);
        var published = DesktopAccepted(await playlists.ReadAsync(SavedPlaylist, token));
        Assert.Equal(saved.Name, published.Name);
        Assert.Equal(saved.Entries.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)),
            published.Entries.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)));
        Assert.Null(DesktopAccepted(await ((INativeLibraryBindingStore)desktop).ReadNativeEntityKeyAsync(Library,
            selected.Binding.LocalCatalogId, NativeEntityKind.Item, StableItem, token)));
        Assert.False(worker.HasItem);
        var native = DesktopAccepted(await new NativeWorkspaceCatalog(desktop, worker).ReadAsync(selected.Binding, token));
        var onward = DesktopAccepted(await desktop.ReadDirectNativeSourceListenersAsync(new(selected.Binding, access.AgreementRevision,
            access.ScopeDigest), native, token));
        Assert.Equal(new[] { StableItem }, onward.Retired);
        var forwarded = Assert.IsType<ReplicaPlaylist>(Assert.Single(onward.Records, entry => entry.Change.RecordId == SavedPlaylist).Change.Entity);
        Assert.Equal(saved.Entries.ToArray(), forwarded.Entries.ToArray());
    }

    /// <summary>Uses the actual enrollment store for independent peer and operator approval.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment pins each Desktop to its own active scope.</remarks>
    private static async Task<NativeReplicaEnrollmentSnapshot> ApproveRegisteredMetadataAsync(IHostNativeReplicaEnrollment enrollment,
        Guid desktop, Guid agreement, CancellationToken token)
    {
        var caller = new AuthenticatedHostInstance(Library, desktop);
        var terms = new NativeReplicaEnrollmentTerms(1, Library, agreement, desktop, Operator, Library, 4, true, true);
        var pending = Result(await enrollment.OfferAsync(Library, agreement, caller, new(terms, ReviewTime.AddHours(1), Guid.NewGuid()), token));
        var one = Result(await enrollment.DecideAsync(Library, agreement, new(Library, Operator, true), Approve(pending), token));
        return Result(await enrollment.DecideAsync(Library, agreement, caller, Approve(one), token));
    }

    /// <summary>Runs the actual baseline receiver, HTTP download and local activation proof before exposing its metadata feed.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume ensures the delta begins from the accepted global cursor.</remarks>
    private static async Task InstallRegisteredMetadataBaselineAsync(RegisteredDesktopFiles files, INativeLibraryWorker worker,
        HttpClient client, Uri endpoint, NativeReplicaEnrollmentSnapshot approved, CancellationToken token, long expectedStartingCheckpoint = 43)
    {
        using var desktop = LiteDbDesktopPlaylistStore.Open(files.Store, true);
        var origin = approved.Terms.DesktopInstanceId;
        var secret = new MetadataToken(origin);
        var manager = new RegisteredNativeReplicaBaselineWorkspace(desktop,
            new HttpRegisteredNativeReplicaEnrollmentHost(client, endpoint, Library, origin, secret),
            new HttpRegisteredNativeReplicaBaselineHost(client, endpoint, Library, origin, secret), worker, files.Stage);
        var root = DesktopAccepted(await desktop.ApproveReceivingRootAsync(files.Music, token));
        var command = new StartRegisteredNativeReplicaBaseline(approved, Guid.NewGuid(), root.Id);
        var routes = new RegisteredNativeReplicaBaselineHandlers(Library, origin, manager).Register(new RequestDispatcher.Builder()).Build();
        var receipt = DesktopAccepted(await routes.SendAsync(command, new(new(Guid.NewGuid(), origin), Guid.NewGuid()), token));
        Assert.Equal(expectedStartingCheckpoint, receipt.StartingCheckpoint);
    }

    /// <summary>Stages, reviews and commits a real approved Desktop native outbox entry using the owning production publisher.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit keeps the author worker off network until the local batch is accepted.</remarks>
    private static async Task ApproveRegisteredMetadataEditAsync(LiteDbDesktopPlaylistStore desktop, RegisteredMetadataOwner owner,
        RegisteredNativeEditAuthority authority, Guid editId, CancellationToken token, bool remove = false, string title = "Reconciled native title")
    {
        var batch = new LibraryBatchHandlers(new(Library, authority.Recipient), desktop, new NativeLocalBatchPublisher(desktop, owner, new MetadataLegacyDenied()));
        var context = new RequestContext(Guid.NewGuid(), authority.Recipient);
        var mode = DesktopAccepted(await batch.HandleAsync(new GetLibraryBatchMode(), context, token));
        if (!mode.IsEnabled)
            DesktopAccepted(await batch.HandleAsync(new SetLibraryBatchMode(true, mode.Revision), new(context, Guid.NewGuid()), token));
        var mapped = DesktopAccepted(await ((INativeLibraryBindingStore)desktop).ReadNativeEntityKeyAsync(Library, authority.Binding.LocalCatalogId, NativeEntityKind.Item, StableItem, token));
        var edit = new NativeApplyIntent(1, new(Library, authority.Access.Enrollment.AgreementId, authority.Recipient, editId), authority.Binding.LocalCatalogId,
            NativeEntityKind.Item, StableItem, owner.Item, remove ? null : owner.Item with { Title = title }, null, mapped!.LastObservedRevision);
        DesktopAccepted(await batch.StageAsync(new LibraryBatchChange.NativeMetadata(edit), new(context, editId), token));
        var reviewed = DesktopAccepted(await batch.HandleAsync(new GetLibraryBatchReview(), context, token));
        DesktopAccepted(await batch.HandleAsync(new CommitLibraryBatch(new(reviewed.Version, reviewed.ReviewId!.Value)), new(context, Guid.NewGuid()), token));
    }

    private static async Task<Outcome<RegisteredNativeCatalogRefresh?>> CatchUpRegisteredAsync(LiteDbDesktopPlaylistStore desktop,
        INativeLibraryWorker worker, HttpRegisteredNativeEditsHost transport, Guid instance, CancellationToken token)
    {
        var state = DesktopAccepted(await desktop.ReadReplicaAsync(Library, instance, token));
        return await new RegisteredNativeMetadataReconciler(Library, instance, desktop, transport, worker).RefreshAsync(state, token);
    }

    private static T DesktopAccepted<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    private sealed record RegisteredDesktopFiles(string Store, string Stage, string Music)
    {
        internal static RegisteredDesktopFiles Create(string root, Guid instance)
        {
            var location = Directory.CreateDirectory(Path.Combine(root, instance.ToString("N"))).FullName;
            return new(Path.Combine(location, "desktop.db"), Directory.CreateDirectory(Path.Combine(location, "private")).FullName,
                Directory.CreateDirectory(Path.Combine(location, "music")).FullName);
        }
    }

    private sealed class MetadataToken(Guid desktop) : IRegisteredHostTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid library, Guid instance, CancellationToken token) =>
            ValueTask.FromResult<string?>(library == Library && instance == desktop ? desktop == Desktop ? "desktop" : "other" : null);
    }

    private sealed class MetadataLegacyDenied : IApprovedLibraryBatchPublisher
    {
        public Task<Outcome<LibraryBatchCommitReceipt>> PublishAsync(LibraryBatchScope scope, LibraryBatchReview reviewed, Guid operationId,
            CancellationToken token) => throw new InvalidOperationException("An approved native edit used the retained legacy publisher.");
    }

    private sealed class LoseFirstRegisteredMetadataReply(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private bool lost;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (!lost && response.IsSuccessStatusCode && request.RequestUri?.AbsolutePath.EndsWith("/native-replica-edits/submit", StringComparison.Ordinal) == true)
            {
                lost = true;
                response.Dispose();
                throw new HttpRequestException("Fixture interrupted the first successful response.");
            }
            return response;
        }
    }

    private sealed class RegisteredMetadataOwner(NativeCatalogInspection? initial = null, long nativeKeyStart = 0, bool allowRestoration = false) : INativeLibraryWorker
    {
        private NativeEntityRecord[] records = initial is null ? [] : [.. initial.Albums, .. initial.Items];
        private readonly Dictionary<NativeReplicaOperationKey, NativeMutationReadback> applied = [];
        private NativeReplicaBaselineReadback? baseline;
        public int Writes { get; private set; }
        public NativeEntityRecord Item => Assert.Single(records, record => record.Kind == NativeEntityKind.Item);
        public bool HasItem => records.Any(record => record.Kind == NativeEntityKind.Item);

        internal void ObserveUnattributedItemRemoval() =>
            records = records.Where(record => record.Kind != NativeEntityKind.Item).ToArray();

        /// <summary>Changes the independently owned native record without authoring the expected application marker.</summary>
        /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind ensures the opposing metadata remains visible with zero replica acknowledgments.</remarks>
        internal void ObserveCompetingTitle(string title)
        {
            var index = Array.FindIndex(records, record => record.Kind == NativeEntityKind.Item);
            records[index] = records[index] with { Title = title };
        }

        /// <summary>Models independent worker state and operation attribution at the pre-code approved native seam.</summary>
        /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind verifies independent physical records, stable ID remapping and mutation receipts.</remarks>
        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var locations = request.Locations;
            if (request.Operation == NativeWorkerOperation.Inspect)
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Inspection: new(
                    new("2.14.1", "3.14", new string('F', 64), true, true), new([], locations.MusicRoot, [], "copy", "embedded"),
                    records.Where(row => row.Kind == NativeEntityKind.Album).ToArray(), records.Where(row => row.Kind == NativeEntityKind.Item).ToArray())));
            if (request.Operation == NativeWorkerOperation.ProvisionReplicaBaseline)
            {
                var approved = Assert.IsType<NativeApprovedReplicaBaseline>(request.Baseline);
                var entries = approved.Intent.Records;
                var assigned = entries.Select((entry, index) => (entry, local: nativeKeyStart + index)).ToDictionary(row => row.entry.StableEntityId, row => row.local);
                records = entries.Select(entry => entry.Record with
                {
                    NativeKey = assigned[entry.StableEntityId], AlbumNativeKey = entry.StableAlbumId is { } album ? assigned[album] : null
                }).ToArray();
                var bytes = new byte[] { 1, 2, 3 };
                File.WriteAllBytes(locations.CatalogPath, bytes);
                baseline = new(approved.Intent.LocalCatalogId, approved.ApprovedIntentDigest, approved.Intent.StartingCheckpoint, locations,
                    Convert.ToHexString(SHA256.HashData(bytes)), entries.Select((entry, index) => new NativeReplicaBaselineMapping(entry.StableEntityId,
                        entry.Record.Kind, records[index].NativeKey, records[index].IdentityDigest)).ToArray());
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Baseline: baseline));
            }
            if (request.Operation == NativeWorkerOperation.ReadReplicaBaseline)
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Baseline: baseline));
            var approval = Assert.IsType<NativeApprovedOperation>(request.Approval);
            var intent = approval.Intent;
            if (request.Operation == NativeWorkerOperation.ReadOutcome)
                return Task.FromResult(applied.TryGetValue(intent.Key, out var recovered) ? new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: recovered) :
                    new NativeWorkerReply(NativeWorkerStatus.Pending));
            Assert.Equal(NativeWorkerOperation.Apply, request.Operation);
            if (intent.Before is not { } before)
                return Task.FromResult(ApplyRestoration(approval));
            var index = Array.FindIndex(records, record => record.Kind == before.Kind && record.NativeKey == before.NativeKey);
            if (index == -1 || !records[index].Fields.SequenceEqual(before.Fields) || (records[index] with { Fields = before.Fields }) != before)
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Stale));
            if (intent.Accepted is { } after)
                records[index] = after;
            else
                records = records.Where(record => record.NativeKey != before.NativeKey || record.Kind != before.Kind).ToArray();
            var observed = new NativeMutationReadback(before.NativeKey, before.Kind, intent.Accepted, intent.Accepted is null, intent.Key, approval.ApprovedIntentDigest);
            applied.Add(intent.Key, observed);
            Writes++;
            return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: observed));
        }

        /// <summary>Models stock restoration only for this fixture's explicitly scoped existing retirement fence.</summary>
        /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind gives the restored record a fresh identity while the real stock fixture verifies physical marker behavior separately.</remarks>
        private NativeWorkerReply ApplyRestoration(NativeApprovedOperation approval)
        {
            var intent = approval.Intent;
            if (!allowRestoration || intent.Restoration is not { } fence || !fence.Matches(intent) || intent.Accepted is not { } desired ||
                records.Any(row => row.Kind == desired.Kind && row.NativeKey == fence.RetiredNativeKey))
                return new(NativeWorkerStatus.Stale);
            var key = Math.Max(fence.RetiredNativeKey, records.Select(row => row.NativeKey).DefaultIfEmpty().Max()) + 1L;
            var identity = Convert.ToHexString(SHA256.HashData(intent.Key.OperationId.ToByteArray()));
            var verified = desired with { NativeKey = key, IdentityDigest = identity };
            records = [.. records, verified];
            var outcome = new NativeMutationReadback(key, desired.Kind, verified, false, intent.Key, approval.ApprovedIntentDigest);
            applied.Add(intent.Key, outcome);
            Writes++;
            return new(NativeWorkerStatus.Success, Mutation: outcome);
        }
    }
}
