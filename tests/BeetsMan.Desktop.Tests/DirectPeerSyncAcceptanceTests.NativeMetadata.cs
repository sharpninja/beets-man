using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed partial class DirectPeerSyncAcceptanceTests
{
    /// <summary>Receives an actual authored outbox edit through the admitted Direct reconciliation coordinator with distinct native Item and Album keys.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind binds real source and recipient app stores, original proof, independent owner readback, and held conflicts.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectNativeMetadataReconcilesScopedLocalKeysAndReopensReceiptWithoutAnotherWrite(bool keepPeer)
    {
        using var peers = new PairingFixture();
        var token = TestContext.Current.CancellationToken;
        var full = peers.Transcript with { Terms = peers.Transcript.Terms with
        {
            RecordKinds = peers.Transcript.Terms.RecordKinds | DirectPeerRecordKinds.CompleteNativeReplicaV1,
            AudioDirections = peers.Transcript.Terms.RecordDirections
        } };
        var snapshot = Guid.NewGuid();
        var digest = DirectPeerAgreementProof.GetTermsDigest(full);
        var directory = Directory.CreateTempSubdirectory("beets-direct-native-metadata-");
        var sourcePath = Path.Combine(directory.FullName, "source.db");
        var targetPath = Path.Combine(directory.FullName, "recipient.db");
        var sourceCatalog = Guid.NewGuid();
        var targetCatalog = Guid.NewGuid();
        var records = BaselineRecords();
        var sourceBefore = records[1].Record with
        {
            Fields = [new("added", NativeFieldKind.Decimal, "1"), new("composer", NativeFieldKind.Text, "Composer"), new("mtime", NativeFieldKind.Decimal, "2")]
        };
        records[1] = records[1] with { Record = sourceBefore };
        var targetDigest = new string('C', 64);
        var localBefore = sourceBefore with { NativeKey = 42, AlbumNativeKey = 41, IdentityDigest = targetDigest,
            Fields = [new("added", NativeFieldKind.Decimal, "5"), new("composer", NativeFieldKind.Text, "Composer"), new("mtime", NativeFieldKind.Decimal, "6")] };
        var sourceWorker = new NativeMetadataOwner(sourceBefore, records[0].Record);
        var targetWorker = new NativeMetadataOwner(localBefore, records[0].Record with { NativeKey = 41, IdentityDigest = targetDigest }) { LoseFirstApplyReply = true };
        var scope = new DirectNativeEditScope(Library, Proposal, snapshot, Linux, Windows, 3, digest);
        try
        {
            using var source = LiteDbDesktopPlaylistStore.Open(sourcePath, allowCreate: true);
            await ApproveMetadataPair(source, peers, full, token);
            await SeedAuthor(source, directory.FullName, sourceCatalog, records, token);
            var sourceSync = new DirectNativeMetadataReconciler(source, sourceWorker);
            var reverse = scope with { AuthorInstanceId = Windows, RecipientInstanceId = Linux };
            Assert.IsType<Outcome<long>.Invalid>(await sourceSync.ReadInboundPositionAsync(reverse, peers.LinuxIdentity, peers.WindowsIdentity, token));
            using (var target = LiteDbDesktopPlaylistStore.Open(targetPath, allowCreate: true))
            {
                AcceptedMetadataOutcome(await ((IWriteUnitOfWork<IDirectPeerIdentityRepository>)target).ExecuteAsync(repository =>
                {
                    repository.Add(new(peers.WindowsIdentity, "native-conflict-fixture", 1));
                    return new Outcome<bool>.Success(true);
                }, token));
                await ApproveMetadataPair(target, peers, full, token);
                var proof = await InstallMetadataBaseline(target, directory.FullName, targetCatalog, snapshot, digest, records, targetDigest, peers, token);
                var sourceBinding = AcceptedMetadataOutcome(await source.ReadDirectNativeSourceAsync(Proposal, digest, peers.LinuxIdentity,
                    peers.WindowsIdentity, token, enroll: true));
                Assert.True(AcceptedMetadataOutcome(await source.ConfirmDirectNativeBaselineRecipientAsync(new(Proposal, digest, snapshot, 0), sourceBinding,
                    proof, peers.LinuxIdentity, peers.WindowsIdentity, token)));
                Assert.Equal(0L, AcceptedMetadataOutcome(await sourceSync.ReadInboundPositionAsync(reverse, peers.LinuxIdentity, peers.WindowsIdentity, token)));
            }

            var first = MetadataChange(sourceCatalog, records[1].StableEntityId, sourceBefore, "Reviewed title", 1);
            await PublishAuthorMetadata(source, sourceWorker, first, token);
            Assert.Equal(1L, AcceptedMetadataOutcome(await sourceSync.ReadOutboundHeadAsync(scope, peers.LinuxIdentity, peers.WindowsIdentity, token)));
            var frame = Assert.IsType<DirectNativeEditFrame>(AcceptedMetadataOutcome(await sourceSync.ReadOutboundAsync(new(scope, 1),
                peers.LinuxIdentity, peers.WindowsIdentity, token)));
            Assert.Equal(records[0].StableEntityId, frame.BeforeAlbumContextId);
            Assert.Equal(records[0].StableEntityId, frame.AcceptedAlbumContextId);
            frame = System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(frame, DirectNativeEditJson.Default.DirectNativeEditFrame),
                DirectNativeEditJson.Default.DirectNativeEditFrame)!;
            using (var target = LiteDbDesktopPlaylistStore.Open(targetPath, allowCreate: false))
            {
                var receiver = new DirectNativeMetadataReconciler(target, targetWorker);
                Assert.IsType<Outcome<DirectNativeEditAck>.Conflict>(await receiver.ApplyInboundAsync(frame with
                {
                    Delivery = frame.Delivery with { Position = 2 }
                }, peers.WindowsIdentity, peers.LinuxIdentity, token));
                Assert.Equal(0, targetWorker.Applies);
                Assert.IsType<Outcome<DirectNativeEditAck>.DependencyFailure>(await receiver.ApplyInboundAsync(frame, peers.WindowsIdentity, peers.LinuxIdentity, token));
                Assert.Equal(0L, AcceptedMetadataOutcome(await receiver.ReadInboundPositionAsync(scope, peers.WindowsIdentity, peers.LinuxIdentity, token)));
                var requested = targetWorker.Requests;
                var reused = ReuseNativePosition(frame);
                var reservation = Assert.IsType<Outcome<DirectNativeEditAck>.Conflict>(await new DirectNativeMetadataReconciler(target, targetWorker)
                    .ApplyInboundAsync(reused, peers.WindowsIdentity, peers.LinuxIdentity, token));
                Assert.Equal("direct-native-edit-position-reserved", reservation.Code);
                Assert.Equal(requested, targetWorker.Requests);
            }

            DirectNativeEditFrame heldFrame;
            using (var target = LiteDbDesktopPlaylistStore.Open(targetPath, allowCreate: false))
            {
                var receiver = new DirectNativeMetadataReconciler(target, targetWorker);
                var receipt = AcceptedMetadataOutcome(await receiver.ApplyInboundAsync(frame, peers.WindowsIdentity, peers.LinuxIdentity, token));
                Assert.Equal((first.Key.OperationId, frame.Delivery.Approval.ApprovedIntentDigest, 1L, 2L),
                    (receipt.Acknowledgment.Key.OperationId, receipt.Acknowledgment.ApprovalDigest, receipt.Acknowledgment.Position, receipt.Acknowledgment.AcceptedNativeRevision));
                Assert.Equal(1, targetWorker.Applies);
                Assert.Equal((42L, (long?)41L, targetDigest, "Reviewed title"),
                    (targetWorker.Current.NativeKey, targetWorker.Current.AlbumNativeKey, targetWorker.Current.IdentityDigest, targetWorker.Current.Title));
                Assert.Equal(receipt, AcceptedMetadataOutcome(await receiver.ApplyInboundAsync(frame, peers.WindowsIdentity, peers.LinuxIdentity, token)));
                var active = Assert.Single(AcceptedMetadataOutcome(await receiver.ReadPendingScopesAsync(peers.WindowsIdentity, token)));
                Assert.Equal((Linux, scope, reverse, 0L, 1L), (active.Peer.InstanceId, active.Inbound, active.Outbound,
                    active.StartingPosition, active.ThroughPosition));
                var reads = targetWorker.Requests;
                var reconnect = AcceptedMetadataOutcome(await receiver.ReadInboundProgressAsync(scope, peers.WindowsIdentity, peers.LinuxIdentity, token));
                Assert.Equal(new DirectNativeEditReceiveProgress(scope, 0, 1, receipt), reconnect);
                Assert.Equal(receipt, AcceptedMetadataOutcome(await receiver.ReadInboundAcknowledgmentAsync(scope, 1, peers.WindowsIdentity, peers.LinuxIdentity, token)));
                Assert.Equal(reads, targetWorker.Requests);
                Assert.IsType<Outcome<DirectNativeEditAck>.Conflict>(await receiver.ApplyInboundAsync(frame with { BeforeAlbumContextId = Guid.NewGuid() },
                    peers.WindowsIdentity, peers.LinuxIdentity, token));
                Assert.True(AcceptedMetadataOutcome(await sourceSync.AcknowledgeOutboundAsync(receipt, peers.LinuxIdentity, peers.WindowsIdentity, token)));
                Assert.Equal(1, targetWorker.Applies);

                var next = MetadataChange(sourceCatalog, records[1].StableEntityId, sourceWorker.Current, "Another approved title", 2);
                await PublishAuthorMetadata(source, sourceWorker, next, token);
                var competing = targetWorker.Current with { Fields = [new("added", NativeFieldKind.Decimal, "5"),
                    new("composer", NativeFieldKind.Text, "Local competing composer"), new("mtime", NativeFieldKind.Decimal, "6")] };
                targetWorker.ReplaceWithCompeting(competing);
                var second = Assert.IsType<DirectNativeEditFrame>(AcceptedMetadataOutcome(await sourceSync.ReadOutboundAsync(new(scope, 2),
                    peers.LinuxIdentity, peers.WindowsIdentity, token)));
                heldFrame = second;
                var conflict = Assert.IsType<Outcome<DirectNativeEditAck>.Conflict>(await receiver.ApplyInboundAsync(second, peers.WindowsIdentity, peers.LinuxIdentity, token));
                Assert.Equal("direct-native-edit-conflict-held", conflict.Code);
                Assert.Equal(1L, AcceptedMetadataOutcome(await receiver.ReadInboundPositionAsync(scope, peers.WindowsIdentity, peers.LinuxIdentity, token)));
                var journal = AcceptedMetadataOutcome(await target.ReadNativeApplyAsync(new(Library, Proposal, Linux, next.Key.OperationId), token));
                Assert.Equal("Local competing composer", journal?.Conflict?.ObservedNative?.Record?.Fields.Single(field => field.Name == "composer").Value);
                Assert.Equal("Composer", journal?.Approval.Intent.Before?.Fields.Single(field => field.Name == "composer").Value);
            }
            if (keepPeer)
                await VerifyDirectKeepPeerAsync(targetPath, targetCatalog, heldFrame, peers, targetWorker, sourceSync, token);
            else
                await VerifyRetainedNativeConflictAsync(targetPath, targetCatalog, scope, records[1].StableEntityId, peers, token);
            using var observed = new LiteDatabase(targetPath);
            var receiptRows = observed.GetCollection<BsonDocument>("pending_operations").Find(Query.EQ("CommandType", "DirectNativeMetadataEdit")).ToArray();
            Assert.Equal(new[] { "Accepted", keepPeer ? "Accepted" : "Prepared" }, receiptRows.OrderBy(row => row["Position"].AsInt64).Select(row => row["State"].AsString).ToArray());
            var retained = Assert.Single(observed.GetCollection<BsonDocument>("native_edit_conflicts").FindAll());
            Assert.Equal(keepPeer ? "Resolved" : "Pending", retained["State"].AsString);
            Assert.Equal(keepPeer, retained["ResolutionOperationId"].IsGuid);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Resumes after a confirmed nonzero source baseline without acknowledging any inherited operation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and ac-durable-reconciliation distinguish imported baseline progress from accepted local replay.</remarks>
    [Fact]
    public async Task DirectNativeReconnectFromNonzeroBaselineDoesNotInventAnAcknowledgment()
    {
        using var peers = new PairingFixture();
        var token = TestContext.Current.CancellationToken;
        var full = peers.Transcript with { Terms = peers.Transcript.Terms with
        {
            RecordKinds = peers.Transcript.Terms.RecordKinds | DirectPeerRecordKinds.CompleteNativeReplicaV1,
            AudioDirections = peers.Transcript.Terms.RecordDirections
        } };
        var directory = Directory.CreateTempSubdirectory("beets-direct-native-reconnect-");
        try
        {
            var snapshot = Guid.NewGuid();
            var records = BaselineRecords();
            var digest = DirectPeerAgreementProof.GetTermsDigest(full);
            using var target = LiteDbDesktopPlaylistStore.Open(Path.Combine(directory.FullName, "replica.db"), allowCreate: true);
            await ApproveMetadataPair(target, peers, full, token);
            await InstallMetadataBaseline(target, directory.FullName, Guid.NewGuid(), snapshot, digest, records, new string('E', 64), peers, token, 47);
            var worker = new NativeMetadataOwner(records[1].Record, records[0].Record);
            var receiver = new DirectNativeMetadataReconciler(target, worker);
            var expected = new DirectNativeEditScope(Library, Proposal, snapshot, Linux, Windows, 3, digest);
            var queued = Assert.Single(AcceptedMetadataOutcome(await receiver.ReadPendingScopesAsync(peers.WindowsIdentity, token)));
            Assert.Equal((expected, 47L, 47L), (queued.Inbound, queued.StartingPosition, queued.ThroughPosition));
            var progress = AcceptedMetadataOutcome(await receiver.ReadInboundProgressAsync(expected, peers.WindowsIdentity, peers.LinuxIdentity, token));
            Assert.Equal(new DirectNativeEditReceiveProgress(expected, 47, 47, null), progress);
            Assert.Null(AcceptedMetadataOutcome(await receiver.ReadInboundAcknowledgmentAsync(expected, 47, peers.WindowsIdentity, peers.LinuxIdentity, token)));
            Assert.Null(AcceptedMetadataOutcome(await receiver.ReadInboundAcknowledgmentAsync(expected, 1, peers.WindowsIdentity, peers.LinuxIdentity, token)));
            Assert.Equal(0, worker.Requests);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Registers both actual signed identities and their complete writable replica consent.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment supplies the production admitted authority for metadata delivery.</remarks>
    private static async Task ApproveMetadataPair(LiteDbDesktopPlaylistStore store, PairingFixture peers, DirectPeerProposalTranscript transcript,
        CancellationToken token)
    {
        var agreement = new DirectPeerAgreementJournal(store, NativeFixtureClock.Instance);
        var proposed = AcceptedMetadataOutcome(await agreement.OpenAsync(transcript, peers.LinuxIdentity, peers.WindowsIdentity, token));
        var local = PairingFixture.Sign(peers.LinuxKey, Linux, proposed.TermsDigest, DirectPeerProofKind.Approve);
        var remote = PairingFixture.Sign(peers.WindowsKey, Windows, proposed.TermsDigest, DirectPeerProofKind.Approve);
        AcceptedMetadataOutcome(await agreement.RecordAsync(Proposal, peers.LinuxIdentity, local, 1, token));
        Assert.True(AcceptedMetadataOutcome(await agreement.RecordAsync(Proposal, peers.WindowsIdentity, remote, 2, token)).IsActive);
    }

    /// <summary>Seeds the actual author's distinct stable native Item and Album reservations.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities exercises source mapping ownership before direct publication.</remarks>
    private static async Task SeedAuthor(LiteDbDesktopPlaylistStore source, string directory, Guid catalog,
        NativeReplicaBaselineEntry[] records, CancellationToken token)
    {
        var owner = (INativeLibraryBindingStore)source;
        var profile = Guid.NewGuid();
        AcceptedMetadataOutcome(await owner.SaveNativeLibraryBindingAsync(new(profile, Library, catalog, Path.Combine(directory, "source.yaml"),
            Path.Combine(directory, "source-native.db"), directory, new string('A', 64), null, 0), 0, token));
        AcceptedMetadataOutcome(await owner.SaveNativeEntityKeysAsync(profile, 1, records.Select(record => new NativeEntityKeyUpdate(new(Library,
            record.Record.Kind, record.StableEntityId, catalog, record.Record.NativeKey, 1, record.Record.IdentityDigest), null)).ToImmutableArray(), token));
    }

    /// <summary>Installs a distinct recipient native binding through the actual baseline owner transaction and source confirmation state.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume ensures native changes never apply to a merely staged replica.</remarks>
    private static async Task<DirectNativePeerBaselineReceipt> InstallMetadataBaseline(LiteDbDesktopPlaylistStore target, string directory, Guid catalog,
        Guid snapshot, string digest, NativeReplicaBaselineEntry[] records, string targetDigest, PairingFixture peers, CancellationToken token, long startingPosition = 0)
    {
        var root = Directory.CreateDirectory(Path.Combine(directory, "target-media")).FullName;
        var approvedRoot = AcceptedMetadataOutcome(await target.ApproveReceivingRootAsync(root, token));
        var scope = new NativeReplicaOperationKey(Library, Proposal, Linux, snapshot);
        var config = Path.Combine(directory, "target.yaml");
        var locations = new NativeLibraryLocations(config, NativeReplicaProvisioning.CatalogPath(directory, scope, catalog), root);
        var manifest = new NativeReplicaBaselineManifest(1, scope, Windows, 3, digest, startingPosition, records, []);
        var manifestDigest = NativeReplicaBaselineProtocol.Digest(manifest);
        var intent = new NativeReplicaProvisioningIntent(1, scope, catalog, manifestDigest, startingPosition, directory, locations, records);
        var approval = new NativeApprovedReplicaBaseline(intent, NativeReplicaProvisioning.ComputeDigest(intent));
        byte[] native = [4, 5, 6];
        File.WriteAllBytes(locations.CatalogPath, native);
        var worker = new ReplicaStageObservation(new(catalog, approval.ApprovedIntentDigest, startingPosition, locations,
            Convert.ToHexString(SHA256.HashData(native)), [.. records.Select((record, index) => new NativeReplicaBaselineMapping(record.StableEntityId,
                record.Record.Kind, 41 + index, targetDigest))])) { ReadbackAvailable = true };
        AcceptedMetadataOutcome(await target.AdmitDirectNativeBaselineAsync(peers.WindowsIdentity,
            new(Proposal, 3, catalog, DirectPeerCatalogChoice.CreateSeparateCatalog, approvedRoot.Id), snapshot, token));
        var job = Assert.Single(AcceptedMetadataOutcome(await target.ReadPendingDirectNativeBaselinesAsync(peers.WindowsIdentity, token)));
        var authority = new DirectNativeBaselineAuthority(peers.WindowsIdentity, peers.LinuxIdentity, 3, digest, catalog, directory, config, root);
        var accepted = AcceptedMetadataOutcome(await new DirectNativeBaselinePublisher(target, worker).PublishAsync(authority, approval, manifest, token));
        Assert.True(AcceptedMetadataOutcome(await target.ConfirmDirectNativeBaselineReceivedAsync(job, accepted, token)));
        return new(manifestDigest, catalog, approval.ApprovedIntentDigest);
    }

    /// <summary>Publishes a private author edit through the real batch stage and durable outbox.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit and FR-LIBRARYREPLICA-001#ac-durable-reconciliation send only verified local reviewed operations.</remarks>
    private static async Task PublishAuthorMetadata(LiteDbDesktopPlaylistStore source, NativeMetadataOwner worker, NativeApplyIntent edit, CancellationToken token)
    {
        var scope = new LibraryBatchScope(Library, Linux);
        var request = new RequestContext(Guid.NewGuid(), Linux);
        var batch = new LibraryBatchHandlers(scope, source, new NativeLocalBatchPublisher(source, worker, new NativeMetadataLegacyDenied()));
        var mode = AcceptedMetadataOutcome(await batch.HandleAsync(new GetLibraryBatchMode(), request, token));
        if (!mode.IsEnabled)
            AcceptedMetadataOutcome(await batch.HandleAsync(new SetLibraryBatchMode(true, mode.Revision), new(request, Guid.NewGuid()), token));
        AcceptedMetadataOutcome(await batch.StageAsync(new LibraryBatchChange.NativeMetadata(edit), new(request, edit.Key.OperationId), token));
        var reviewed = AcceptedMetadataOutcome(await batch.HandleAsync(new GetLibraryBatchReview(), request, token));
        AcceptedMetadataOutcome(await batch.HandleAsync(new CommitLibraryBatch(new(reviewed.Version, reviewed.ReviewId!.Value)), new(request, Guid.NewGuid()), token));
    }

    private static NativeApplyIntent MetadataChange(Guid catalog, Guid stable, NativeEntityRecord before, string title, long revision) =>
        new(1, new(Library, Proposal, Linux, Guid.NewGuid()), catalog, NativeEntityKind.Item, stable, before, before with { Title = title }, null, revision);

    /// <summary>Produces a different internally consistent authored operation that tries to reuse an already pinned position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation rejects competing operation IDs before a physical owner is read.</remarks>
    private static DirectNativeEditFrame ReuseNativePosition(DirectNativeEditFrame frame)
    {
        var delivery = frame.Delivery;
        var intent = delivery.Approval.Intent;
        var key = intent.Key with { OperationId = Guid.NewGuid() };
        var replacement = intent with { Key = key };
        var digest = NativeApprovalDigest.Compute(replacement);
        return frame with { Delivery = delivery with
        {
            Key = delivery.Key with { OperationId = key.OperationId }, Approval = new(replacement, digest),
            Readback = delivery.Readback with { OwningOperation = key, OwningApprovalDigest = digest }
        } };
    }

    private static T AcceptedMetadataOutcome<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    private sealed class NativeMetadataLegacyDenied : IApprovedLibraryBatchPublisher
    {
        public Task<Outcome<LibraryBatchCommitReceipt>> PublishAsync(LibraryBatchScope scope, LibraryBatchReview review,
            Guid operationId, CancellationToken token) => throw new InvalidOperationException("Native metadata must remain local until verified.");
    }

    /// <summary>Provides a separate native owner with full field comparison and recoverable physical operation attribution.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind supplies controlled physical evidence so the actual app owner cannot infer acceptance from a reused value.</remarks>
    private sealed class NativeMetadataOwner(NativeEntityRecord initial, NativeEntityRecord album) : INativeLibraryWorker
    {
        private readonly Dictionary<NativeReplicaOperationKey, NativeMutationReadback> effects = [];
        internal int Applies { get; private set; }
        internal int Requests { get; private set; }
        internal bool LoseFirstApplyReply { get; init; }
        internal int? LoseReadbackAfterApplyCount { get; set; }
        internal NativeEntityRecord Current { get; private set; } = initial;

        internal void ReplaceWithCompeting(NativeEntityRecord row) => Current = row;

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            Requests++;
            if (request.Operation == NativeWorkerOperation.Inspect)
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Inspection: new(new("2.14.1", "3.14",
                    new string('A', 64), true, true), new([], request.Locations.MusicRoot, [], "copy", "embedded"), [album], [Current])));
            var approval = request.Approval!;
            var intent = approval.Intent;
            if (request.Operation == NativeWorkerOperation.ReadOutcome)
            {
                if (!effects.TryGetValue(intent.Key, out var observed))
                    return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Pending));
                if (LoseReadbackAfterApplyCount == Applies)
                {
                    LoseReadbackAfterApplyCount = null;
                    return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Unavailable, "lost-native-resolution-readback"));
                }
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: observed));
            }
            Assert.Equal(NativeWorkerOperation.Apply, request.Operation);
            if (intent.Before is not { } before || !Equals(before with { Fields = Array.Empty<NativeField>() }, Current with { Fields = Array.Empty<NativeField>() }) ||
                !before.Fields.SequenceEqual(Current.Fields))
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Stale, "native-before-record-changed"));
            Applies++;
            Current = intent.Accepted!;
            var readback = new NativeMutationReadback(Current.NativeKey, Current.Kind, Current, false, intent.Key, approval.ApprovedIntentDigest);
            effects.Add(intent.Key, readback);
            return Task.FromResult(LoseFirstApplyReply && Applies == 1 ? new NativeWorkerReply(NativeWorkerStatus.Unavailable, "lost-native-metadata-response") :
                new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: readback));
        }
    }
}
