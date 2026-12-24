using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Transfers a complete native manifest over authenticated sockets and binds the recipient's durable native receipt.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-baseline-resume bind the real Direct channel, local admission, native stage port, and app-owned publication.</remarks>
    [Fact]
    public async Task CompleteNativeBaselineTransfersThroughPinnedDirectChannelAndReopensBothReceipts()
    {
        using var sourceCertificate = CreateCertificate();
        using var targetCertificate = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("beets-native-baseline-wire-");
        try
        {
            var sourceId = new DirectPeerPublicIdentity(Guid.NewGuid(), Key(sourceCertificate));
            var targetId = new DirectPeerPublicIdentity(Guid.NewGuid(), Key(targetCertificate));
            var library = Guid.NewGuid();
            var agreement = Guid.NewGuid();
            var snapshot = Guid.NewGuid();
            var targetCatalog = Guid.NewGuid();
            var sourceCatalog = Guid.NewGuid();
            var sourceStorePath = Path.Combine(directory.FullName, "source.db");
            var targetStorePath = Path.Combine(directory.FullName, "target.db");
            var sourceRoot = directory.CreateSubdirectory("original-music").FullName;
            var targetRoot = directory.CreateSubdirectory("replica-music").FullName;
            var sourceNative = Path.Combine(directory.FullName, "original-native.db");
            byte[] originalBytes = [12, 13, 14];
            File.WriteAllBytes(sourceNative, originalBytes);
            var capabilityDigest = new string('A', 64);
            var sourceLocations = new NativeLibraryLocations(Path.Combine(directory.FullName, "source.yaml"), sourceNative, sourceRoot);
            var worker = new NativeBaselineTransportFixture(capabilityDigest);
            var receiverStage = Path.Combine(directory.FullName, "received");
            var sourceStage = Path.Combine(directory.FullName, "exported");
            var staged = Path.Combine(receiverStage, agreement.ToString("N"), snapshot.ToString("N"), "baseline.json");
            var terms = new DirectPeerTerms(library, sourceId.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1,
                DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator,
                DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator);
            var proof = new DirectPeerProposalTranscript(agreement, sourceId, targetId, [.. Enumerable.Repeat((byte)1, 32)],
                [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(2));
            var digest = DirectPeerAgreementProof.GetTermsDigest(proof);
            var approveSource = Sign(sourceCertificate, sourceId.InstanceId, digest, DirectPeerProofKind.Approve);
            var approveTarget = Sign(targetCertificate, targetId.InstanceId, digest, DirectPeerProofKind.Approve);
            byte[] prefix;
            string sealedHeader;

            using (var source = LiteDbDesktopPlaylistStore.Open(sourceStorePath, allowCreate: true))
            using (var target = LiteDbDesktopPlaylistStore.Open(targetStorePath, allowCreate: true))
            {
                var sourceJournal = new DirectPeerAgreementJournal(source, TimeProvider.System);
                var targetJournal = new DirectPeerAgreementJournal(target, TimeProvider.System);
                Assert.True(VerifyAccepted(await sourceJournal.OpenAsync(proof, sourceId, targetId, token)).Transcript.Terms.IsCompleteNativeReplica);
                VerifyAccepted(await targetJournal.OpenAsync(proof, targetId, sourceId, token));
                foreach (var journal in new[] { sourceJournal, targetJournal })
                {
                    Assert.False(VerifyAccepted(await journal.RecordAsync(agreement, sourceId, approveSource, 1, token)).IsActive);
                    Assert.True(VerifyAccepted(await journal.RecordAsync(agreement, targetId, approveTarget, 2, token)).IsActive);
                }
                Assert.IsType<Outcome<NativeLibraryBinding>.Success>(await ((INativeLibraryBindingStore)source).SaveNativeLibraryBindingAsync(
                    new(source.StoreId, library, sourceCatalog, sourceLocations.ConfigurationPath, sourceNative, sourceRoot, capabilityDigest, null, 0), 0, token));
                var approvedRoot = Assert.IsType<Outcome<DirectPeerReceivingRoot>.Success>(
                    await target.ApproveReceivingRootAsync(targetRoot, token)).Value;
                var receiver = new DirectNativeBaselineWorkspace(target, new(target, worker), receiverStage);
                Assert.IsType<Outcome<DirectPeerSyncAdmission>.Success>(await receiver.AdmitAsync(targetId,
                    new(agreement, 3, targetCatalog, DirectPeerCatalogChoice.CreateSeparateCatalog, approvedRoot.Id), snapshot, token));
                prefix = await TransferAsync(source, target, interrupt: true);
                Assert.Equal(prefix, await File.ReadAllBytesAsync(staged, token));
                sealedHeader = await File.ReadAllTextAsync(staged + ".sha256", token);
            }

            using (var pending = new LiteDatabase(targetStorePath))
            {
                Assert.Null(pending.GetCollection<BsonDocument>("native_library_bindings").FindById(targetCatalog));
                Assert.Equal(0, pending.GetCollection<BsonDocument>("native_entity_keys").Count());
                Assert.Equal(0, pending.GetCollection<BsonDocument>("direct_peer_checkpoints").Count());
            }
            using (var source = LiteDbDesktopPlaylistStore.Open(sourceStorePath, allowCreate: false))
            using (var target = LiteDbDesktopPlaylistStore.Open(targetStorePath, allowCreate: false))
            {
                Assert.Equal(prefix, await File.ReadAllBytesAsync(staged, token));
                Assert.Equal(sealedHeader, await File.ReadAllTextAsync(staged + ".sha256", token));
                _ = await TransferAsync(source, target, interrupt: false);
            }

            var manifestBytes = await File.ReadAllBytesAsync(staged, token);
            Assert.Equal(prefix, manifestBytes[..prefix.Length]);
            Assert.Equal(sealedHeader, await File.ReadAllTextAsync(staged + ".sha256", token));
            var wire = Assert.IsType<NativeReplicaBaselineManifest>(
                JsonSerializer.Deserialize(manifestBytes, NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest));
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(sourceStage, $"{agreement:N}-{snapshot:N}.native-baseline"), token), manifestBytes);
            var album = Assert.Single(wire.Records, row => row.Record.Kind == NativeEntityKind.Album);
            var recording = Assert.Single(wire.Records, row => row.Record.Title == "Shared album track");
            var singleton = Assert.Single(wire.Records, row => row.Record.Title == "Shared singleton");
            Assert.Equal(("Shared record", 1984), (album.Record.Title, album.Record.Year));
            Assert.Equal(((Guid?)album.StableEntityId, 1984), (recording.StableAlbumId, recording.Record.Year));
            Assert.Equal(((Guid?)null, 1991), (singleton.StableAlbumId, singleton.Record.Year));
            using var senderDb = new LiteDatabase(sourceStorePath);
            using var receiverDb = new LiteDatabase(targetStorePath);
            var retained = senderDb.GetCollection<BsonDocument>("direct_peer_admissions").FindById($"{targetId.InstanceId:N}:{snapshot:N}")["Result"];
            Assert.Equal(targetCatalog, retained["ReceiverCatalogId"].AsGuid);
            Assert.Equal(snapshot, retained["SnapshotId"].AsGuid);
            var selected = receiverDb.GetCollection<BsonDocument>("native_library_bindings").FindById(targetCatalog);
            Assert.Equal(library, selected["LibraryId"].AsGuid);
            var mapped = receiverDb.GetCollection<BsonDocument>("native_entity_keys").FindAll().ToArray();
            Assert.Equal(wire.Records.Select(row => row.StableEntityId).Order(), mapped.Select(row => row["StableEntityId"].AsGuid).Order());
            var checkpoints = receiverDb.GetCollection<BsonDocument>("direct_peer_checkpoints");
            Assert.Equal(2, checkpoints.Count());
            AssertCheckpoint(sourceId.InstanceId, wire.StartingCheckpoint);
            AssertCheckpoint(targetId.InstanceId, 0);
            Assert.Equal(originalBytes, File.ReadAllBytes(sourceNative));
            Assert.Empty(Directory.GetFiles(targetRoot));

            void AssertCheckpoint(Guid origin, long position)
            {
                var row = checkpoints.FindById($"{agreement:N}:{origin:N}");
                Assert.Equal((snapshot, library, position),
                    (row["ActiveSnapshotId"].AsGuid, row["LibraryId"].AsGuid, row["ThroughSequence"].AsInt64));
            }

            async Task<byte[]> TransferAsync(LiteDbDesktopPlaylistStore source, LiteDbDesktopPlaylistStore target, bool interrupt)
            {
                var sourceJournal = new DirectPeerAgreementJournal(source, TimeProvider.System);
                var targetJournal = new DirectPeerAgreementJournal(target, TimeProvider.System);
                var receiver = new DirectNativeBaselineWorkspace(target, new(target, worker), receiverStage);
                var job = Assert.Single(MediaSuccess(await receiver.ReadPendingAsync(targetId, token)));
                var exporter = new DirectNativeBaselineSource(source, source, new(source, worker), sourceStage);
                var sent = await WithPairAsync(sourceCertificate, targetCertificate, targetId.SubjectPublicKeyInfo, sourceId.SubjectPublicKeyInfo,
                    async (server, client, cancellation) =>
                    {
                        var accepting = DirectPeerPairingSession.OpenAsync(server, sourceJournal, sourceId, targetId, cancellation);
                        var connecting = DirectPeerPairingSession.OpenAsync(client, targetJournal, targetId, sourceId, cancellation);
                        await Task.WhenAll(accepting, connecting);
                        var receive = receiver.TransferAsync(await connecting, job, cancellation, cancellation);
                        var request = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(cancellation));
                        Assert.Equal(DirectPeerControlKind.NativeBaselinePull, request.Kind);
                        var pull = DirectNativeBaselineWire.ReadPull(request);
                        Assert.Equal((snapshot, job.ScopeDigest, interrupt ? 0L : DirectNativeBaselineWire.ChunkBytes),
                            (pull.SnapshotId, pull.ScopeDigest, pull.Offset));
                        if (interrupt)
                            return await CutAfterNativeManifestPrefixAsync(server, exporter, request, pull, receive, sourceId, targetId, cancellation);
                        await Task.WhenAll(receive, (await accepting).ServeNativeBaselineAsync(request, exporter, cancellation, cancellation));
                        return Array.Empty<byte>();
                    }, token);
                Assert.Equal(interrupt ? 1 : 0, MediaSuccess(await receiver.ReadPendingAsync(targetId, token)).Count);
                return sent;
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<byte[]> CutAfterNativeManifestPrefixAsync(DirectPeerControlChannel server, DirectNativeBaselineSource exporter,
        DirectPeerControlFrame request, DirectNativeBaselinePull pull, Task receiving, DirectPeerPublicIdentity source,
        DirectPeerPublicIdentity target, CancellationToken token)
    {
        await using var payload = Assert.IsType<DirectNativeBaselinePayload>(await exporter.OpenAsync(pull, source, target, token));
        var bytes = new byte[DirectNativeBaselineWire.ChunkBytes];
        Assert.True(payload.Stream.Length > bytes.Length);
        Assert.True(await exporter.AllowsRangeAsync(pull, payload, source, target, token));
        var header = DirectNativeBaselineWire.WriteHeader(new(pull.SnapshotId, payload.Stream.Length, payload.Sha256));
        await server.WriteAsync(new(DirectPeerControlKind.NativeBaselineManifest, request.ScopeId, request.CorrelationId, header), token);
        await payload.Stream.ReadExactlyAsync(bytes, token);
        await server.WriteAsync(new(DirectPeerControlKind.NativeBaselineChunk, request.ScopeId, request.CorrelationId,
            DirectNativeBaselineWire.WriteChunk(0, bytes)), token);
        await server.DisposeAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => receiving);
        return bytes;
    }

    private sealed class NativeBaselineTransportFixture(string capabilityDigest) : INativeLibraryWorker
    {
        private static readonly byte[] VerifiedNativeBytes = [1, 2, 3];
        private static readonly NativeEntityRecord[] Albums = [Record(NativeEntityKind.Album, 21, "Shared record", null, null, 1984)];
        private static readonly NativeEntityRecord[] Items =
        [
            Record(NativeEntityKind.Item, 31, "Shared album track", 21, "album/track.flac", 1984) with
            {
                Fields = [new("comments", NativeFieldKind.Text, new string('a', 65536))]
            },
            Record(NativeEntityKind.Item, 32, "Shared singleton", null, "single.flac", 1991)
        ];

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            if (request.Operation == NativeWorkerOperation.Inspect)
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Inspection: new(
                    new("2.14.1", "3.14", capabilityDigest, true, true), new([], request.Locations.MusicRoot, [], "copy", "embedded"), Albums, Items)));
            var baseline = request.Baseline!;
            if (request.Operation == NativeWorkerOperation.ProvisionReplicaBaseline)
                File.WriteAllBytes(request.Locations.CatalogPath, VerifiedNativeBytes);
            return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Baseline: new(baseline.Intent.LocalCatalogId,
                baseline.ApprovedIntentDigest, baseline.Intent.StartingCheckpoint, request.Locations,
                Convert.ToHexString(SHA256.HashData(VerifiedNativeBytes)), [.. baseline.Intent.Records.Select((record, index) =>
                    new NativeReplicaBaselineMapping(record.StableEntityId, record.Record.Kind, 41 + index, record.Record.IdentityDigest))])));
        }

        private static NativeEntityRecord Record(NativeEntityKind kind, long key, string title, long? album, string? path, int year) =>
            new(kind, key, title, "Artist", "", "", album, path, "", year, 0, 0, 0, new string('F', 64), []);
    }
}
