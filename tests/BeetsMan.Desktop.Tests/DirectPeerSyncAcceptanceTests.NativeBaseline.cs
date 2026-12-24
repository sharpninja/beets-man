using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed partial class DirectPeerSyncAcceptanceTests
{
    /// <summary>Requires fresh reciprocal consent for the complete native mode and commits stable metadata with its starting cursor.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-baseline-resume bind the approved album, item and singleton baseline to the owning desktop repository.</remarks>
    [Fact]
    public async Task CompleteNativeBaselinePublishesOnlyVerifiedOwnerAndCheckpointUnderCurrentConsent()
    {
        using var peers = new PairingFixture();
        var legacy = peers.Transcript;
        var full = legacy with
        {
            Terms = legacy.Terms with
            {
                RecordKinds = legacy.Terms.RecordKinds | DirectPeerRecordKinds.CompleteNativeReplicaV1,
                AudioDirections = legacy.Terms.RecordDirections
            }
        };
        Assert.False(DirectPeerAgreementProof.IsValid(full with { Terms = full.Terms with { AudioDirections = legacy.Terms.AudioDirections } }));
        Assert.NotEqual(DirectPeerAgreementProof.GetTermsDigest(legacy), DirectPeerAgreementProof.GetTermsDigest(full));

        var directory = Directory.CreateTempSubdirectory("beets-native-publication-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "desktop.db");
            var config = Path.Combine(directory.FullName, "replica.yaml");
            var music = directory.CreateSubdirectory("replica-audio").FullName;
            var privateBytes = new byte[] { 12, 13, 14 };
            var privateFile = Path.Combine(directory.FullName, "private-native.db");
            File.WriteAllBytes(privateFile, privateBytes);
            var profile = Guid.Parse("72000000-0000-0000-0000-000000000001");
            var catalog = Guid.Parse("72000000-0000-0000-0000-000000000002");
            var snapshot = Guid.Parse("72000000-0000-0000-0000-000000000003");
            var key = new NativeReplicaOperationKey(Library, Proposal, Linux, snapshot);
            var locations = new NativeLibraryLocations(config, NativeReplicaProvisioning.CatalogPath(directory.FullName, key, catalog), music);
            var records = BaselineRecords();
            var playlistId = Guid.Parse("72000000-0000-0000-0000-000000000007");
            var entryId = Guid.Parse("72000000-0000-0000-0000-000000000008");
            var listeners = new CatalogSnapshotRecord[] { new(21, new(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert,
                playlistId, new ReplicaPlaylist("Late night", 6, [new(entryId, records[1].StableEntityId, records[0].StableEntityId)]))) };
            var manifest = new NativeReplicaBaselineManifest(1, key, Windows, 3, DirectPeerAgreementProof.GetTermsDigest(full), 42, records, listeners);
            var intent = new NativeReplicaProvisioningIntent(1, key, catalog, NativeReplicaBaselineProtocol.Digest(manifest), 42,
                directory.FullName, locations, records);
            var approved = new NativeApprovedReplicaBaseline(intent, NativeReplicaProvisioning.ComputeDigest(intent));
            var verifiedBytes = new byte[] { 1, 2, 3 };
            var verifiedHash = Convert.ToHexString(SHA256.HashData(verifiedBytes));
            var observed = records.Select((entry, index) => new NativeReplicaBaselineMapping(entry.StableEntityId, entry.Record.Kind,
                index + 41, new string('F', 64))).ToArray();
            var worker = new ReplicaStageObservation(new(catalog, approved.ApprovedIntentDigest, 42, locations, verifiedHash, observed));

            using (var original = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                var journal = new DirectPeerAgreementJournal(original, NativeFixtureClock.Instance);
                var opened = Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(
                    await journal.OpenAsync(full, peers.WindowsIdentity, peers.LinuxIdentity, TestContext.Current.CancellationToken)).Value;
                var local = PairingFixture.Sign(peers.WindowsKey, Windows, opened.TermsDigest, DirectPeerProofKind.Approve);
                var source = PairingFixture.Sign(peers.LinuxKey, Linux, opened.TermsDigest, DirectPeerProofKind.Approve);
                var oldSource = PairingFixture.Sign(peers.LinuxKey, Linux, DirectPeerAgreementProof.GetTermsDigest(legacy), DirectPeerProofKind.Approve);
                Assert.IsType<Outcome<DirectPeerAgreementState>.Invalid>(
                    await journal.RecordAsync(Proposal, peers.LinuxIdentity, oldSource, null, TestContext.Current.CancellationToken));
                Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(
                    await journal.RecordAsync(Proposal, peers.WindowsIdentity, local, null, TestContext.Current.CancellationToken));

                var authority = new DirectNativeBaselineAuthority(peers.WindowsIdentity, peers.LinuxIdentity, opened.Revision + 2,
                    opened.TermsDigest, profile, directory.FullName, config, music);
                var publish = new DirectNativeBaselinePublisher(original, worker);
                Assert.IsType<Outcome<DirectNativeBaselineReceipt>.Invalid>(
                    await publish.PublishAsync(authority, approved, manifest, TestContext.Current.CancellationToken));
                Assert.Equal(0, worker.Calls);
                Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(
                    await journal.RecordAsync(Proposal, peers.LinuxIdentity, source, null, TestContext.Current.CancellationToken));

                Assert.IsType<Outcome<DirectNativeBaselineReceipt>.DependencyFailure>(
                    await publish.PublishAsync(authority, approved, manifest, TestContext.Current.CancellationToken));
                var bindingStore = (INativeLibraryBindingStore)original;
                Assert.Null(Assert.IsType<Outcome<NativeLibraryBinding?>.Success>(
                    await bindingStore.ReadNativeLibraryBindingAsync(profile, TestContext.Current.CancellationToken)).Value);

                File.WriteAllBytes(locations.CatalogPath, verifiedBytes);
                worker.ReadbackAvailable = true;
                var receipt = Assert.IsType<Outcome<DirectNativeBaselineReceipt>.Success>(
                    await publish.PublishAsync(authority, approved, manifest, TestContext.Current.CancellationToken)).Value;
                Assert.Equal((catalog, snapshot, 42L, verifiedHash), (receipt.LocalCatalogId, receipt.SnapshotId, receipt.StartingCheckpoint,
                    receipt.CatalogSha256));
            }

            using (var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var journal = new DirectPeerAgreementJournal(reopened, NativeFixtureClock.Instance);
                var current = Assert.IsType<Outcome<DirectPeerAgreementState?>.Success>(
                    await journal.ReadAsync(Proposal, TestContext.Current.CancellationToken)).Value!;
                var authority = new DirectNativeBaselineAuthority(peers.WindowsIdentity, peers.LinuxIdentity, current.Revision,
                    current.TermsDigest, profile, directory.FullName, config, music);
                var publisher = new DirectNativeBaselinePublisher(reopened, worker);
                var calls = worker.Calls;
                var replay = Assert.IsType<Outcome<DirectNativeBaselineReceipt>.Success>(
                    await publisher.PublishAsync(authority, approved, manifest, TestContext.Current.CancellationToken)).Value;
                Assert.Equal(42, replay.StartingCheckpoint);
                Assert.Equal(calls, worker.Calls);
                var revoke = PairingFixture.Sign(peers.LinuxKey, Linux, current.TermsDigest, DirectPeerProofKind.Revoke);
                Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(
                    await journal.RecordAsync(Proposal, peers.LinuxIdentity, revoke, null, TestContext.Current.CancellationToken));
                Assert.IsType<Outcome<DirectNativeBaselineReceipt>.Invalid>(
                    await publisher.PublishAsync(authority, approved, manifest, TestContext.Current.CancellationToken));
                Assert.Equal(calls, worker.Calls);
            }

            using var appStore = new LiteDatabase(path);
            var persisted = appStore.GetCollection<BsonDocument>("native_entity_keys").FindAll().ToArray();
            Assert.Equal(3, persisted.Length);
            Assert.Equal(observed.Select(row => row.NativeKey).Order(), persisted.Select(row => row["NativeKey"].AsInt64).Order());
            var cursor = appStore.GetCollection<BsonDocument>("direct_peer_checkpoints").FindById($"{Proposal:N}:{Linux:N}");
            Assert.Equal(snapshot, cursor["ActiveSnapshotId"].AsGuid);
            Assert.Equal(42, cursor["ThroughSequence"].AsInt64);
            var playlist = appStore.GetCollection<BsonDocument>("catalog_playlists").FindById(playlistId);
            var entry = Assert.Single(playlist["Entries"].AsArray);
            Assert.Equal((entryId, records[1].StableEntityId, records[0].StableEntityId),
                (entry["EntryId"].AsGuid, entry["TrackId"].AsGuid, entry["AlbumContextId"].AsGuid));
            var enrolled = appStore.GetCollection<BsonDocument>("native_replica_bindings").FindAll();
            Assert.Equal("Revoked", Assert.Single(enrolled)["State"].AsString);
            Assert.Equal(privateBytes, File.ReadAllBytes(privateFile));
            Assert.Equal(verifiedBytes, File.ReadAllBytes(locations.CatalogPath));
        }
        finally { directory.Delete(true); }
    }

    private static NativeReplicaBaselineEntry[] BaselineRecords()
    {
        var album = Guid.Parse("72000000-0000-0000-0000-000000000004");
        var item = Guid.Parse("72000000-0000-0000-0000-000000000005");
        var singleton = Guid.Parse("72000000-0000-0000-0000-000000000006");
        return
        [
            new(album, null, Row(NativeEntityKind.Album, 21, "Shared record", null, null, 1984)),
            new(item, album, Row(NativeEntityKind.Item, 31, "Shared album track", 21, "album/track.flac", 1984)),
            new(singleton, null, Row(NativeEntityKind.Item, 32, "Shared singleton", null, "single.flac", 1991))
        ];

        static NativeEntityRecord Row(NativeEntityKind kind, long id, string title, long? album, string? path, int year) =>
            new(kind, id, title, "Artist", "", "", album, path, "", year, 0, 0, 0, new string('B', 64), []);
    }

    private sealed class NativeFixtureClock : TimeProvider
    {
        internal static NativeFixtureClock Instance { get; } = new();
        public override DateTimeOffset GetUtcNow() => PairingTime;
    }

    private sealed class ReplicaStageObservation(NativeReplicaBaselineReadback readback) : INativeLibraryWorker
    {
        internal bool ReadbackAvailable { get; set; }
        internal int Calls { get; private set; }

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(request.Operation switch
            {
                NativeWorkerOperation.ProvisionReplicaBaseline => new NativeWorkerReply(NativeWorkerStatus.Success, Baseline: readback),
                NativeWorkerOperation.ReadReplicaBaseline when ReadbackAvailable => new(NativeWorkerStatus.Success, Baseline: readback),
                NativeWorkerOperation.Inspect when ReadbackAvailable => new(NativeWorkerStatus.Success, Inspection:
                    new(new("2.14.1", "3.14", new string('C', 64), true, true), new([], readback.Locations.MusicRoot, [], "copy", "embedded"), [], [])),
                _ => new(NativeWorkerStatus.Pending, "native-replica-baseline-pending")
            });
        }
    }
}
