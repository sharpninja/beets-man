using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Exercises native media over mutually authenticated TLS with separately owned durable receiver checkpoints.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind ties the real range codec and filesystem owner to the approved baseline identity.</remarks>
    [Fact]
    public async Task NativeMediaResumesAcrossConnectionsAndRevocationPreservesBytes()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var senderCertificate = CreateCertificate();
        using var receiverCertificate = CreateCertificate();
        var directory = Directory.CreateTempSubdirectory("beets-native-media-wire-");
        try
        {
            var sourceRoot = directory.CreateSubdirectory("source").FullName;
            var receiveRoot = directory.CreateSubdirectory("receiver").FullName;
            using var sending = LiteDbDesktopPlaylistStore.Open(Path.Combine(directory.FullName, "sender.db"), allowCreate: true);
            using var receiving = LiteDbDesktopPlaylistStore.Open(Path.Combine(directory.FullName, "receiver.db"), allowCreate: true);
            var endpoints = new MediaEndpoints(senderCertificate, receiverCertificate,
                new DirectPeerAgreementJournal(sending, TimeProvider.System), new DirectPeerAgreementJournal(receiving, TimeProvider.System),
                new DirectPeerPublicIdentity(Guid.NewGuid(), Key(senderCertificate)), new DirectPeerPublicIdentity(Guid.NewGuid(), Key(receiverCertificate)));
            var content = Enumerable.Range(0, DirectNativeMediaWire.ChunkBytes * 2 + 19).Select(index => (byte)(index % 251)).ToArray();
            const string name = "contained.flac";
            await File.WriteAllBytesAsync(Path.Combine(sourceRoot, name), content, token);
            var approvedBaseline = MediaBaseline(directory.FullName, receiveRoot, endpoints.Sender, name);
            var request = new DirectNativeMediaRequest(MediaDigest([30]), NativeReplicaMedia.ScopeFor(approvedBaseline));
            var approvedMedia = await NativeReplicaMediaOwner.CaptureManifestAsync(sourceRoot, approvedBaseline, token);
            var fixture = new NativeMediaSourceFixture(sourceRoot, request, approvedMedia, endpoints);
            var checkpoint = Path.Combine(directory.FullName, "checkpoint.json");
            var receiver = new NativeMediaReceiverFixture(receiveRoot, checkpoint, approvedMedia, fixture, endpoints) { InterruptFirstRange = true };

            var manifest = await NativeMediaConnectionAsync(endpoints, fixture,
                session => session.PullNativeMediaManifestAsync(request, approvedBaseline, receiver, token), token);
            var admitted = Assert.IsType<Outcome<NativeApprovedReplicaMedia>.Success>(manifest).Value;
            var offered = Assert.Single(admitted.Manifest.Files);
            var file = new DirectNativeMediaFileRequest(request, admitted.ApprovedManifestDigest, offered.FileId);
            var interrupted = await NativeMediaConnectionAsync(endpoints, fixture, session => session.PullNativeMediaFileAsync(file, admitted, receiver, token), token);
            Assert.IsType<Outcome<NativeReplicaMediaReadback>.DependencyFailure>(interrupted);
            Assert.Equal(DirectNativeMediaWire.ChunkBytes, receiver.ReadCheckpoint(file).VerifiedBytes);
            Assert.False(File.Exists(Path.Combine(receiveRoot, name)));

            fixture.Live = true;
            var reopened = new NativeMediaReceiverFixture(receiveRoot, checkpoint, approvedMedia, fixture, endpoints);
            var resumed = await NativeMediaConnectionAsync(endpoints, fixture,
                session => session.PullNativeMediaFileAsync(file, admitted, reopened, token), token);
            var completed = Assert.IsType<Outcome<NativeReplicaMediaReadback>.Success>(resumed).Value;
            Assert.Equal(NativeReplicaMediaStatus.Complete, completed.Status);
            Assert.True(NativeReplicaMedia.IsComplete(admitted, [completed]));
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(receiveRoot, name), token));

            reopened.Live = false;
            var denied = await NativeMediaConnectionAsync(endpoints, fixture,
                session => session.PullNativeMediaFileAsync(file, admitted, reopened, token), token);
            Assert.IsType<Outcome<NativeReplicaMediaReadback>.Conflict>(denied);
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(receiveRoot, name), token));
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(sourceRoot, name), token));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static Task<T> NativeMediaConnectionAsync<T>(MediaEndpoints endpoints, IDirectNativeMediaSource source,
        Func<DirectPeerPairingSession, Task<T>> receive, CancellationToken token) => WithPairAsync(endpoints.SenderCertificate,
            endpoints.ReceiverCertificate, Key(endpoints.ReceiverCertificate), Key(endpoints.SenderCertificate), async (server, client, wire) =>
            {
                var sending = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, endpoints.Sender, endpoints.Receiver, wire);
                var receiving = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, endpoints.Receiver, endpoints.Sender, wire);
                await Task.WhenAll(sending, receiving);
                var accepting = ServeAsync();
                try { return await receive(await receiving); }
                finally
                {
                    await client.DisposeAsync();
                    await accepting;
                }

                async Task ServeAsync()
                {
                    try
                    {
                        var paired = await sending;
                        switch (await server.ReadAsync(wire))
                        {
                            case { Kind: DirectPeerControlKind.NativeMediaManifestPull } manifest:
                                await paired.ServeNativeMediaManifestAsync(manifest, source, wire);
                                break;
                            case { Kind: DirectPeerControlKind.NativeMediaFileOpen } file:
                                await paired.ServeNativeMediaFileAsync(file, source, wire);
                                break;
                        }
                    }
                    finally { await server.DisposeAsync(); }
                }
            }, token);

    private static NativeApprovedReplicaBaseline MediaBaseline(string owner, string root, DirectPeerPublicIdentity source, string path)
    {
        var key = new NativeReplicaOperationKey(Guid.NewGuid(), Guid.NewGuid(), source.InstanceId, Guid.NewGuid());
        var catalog = Guid.NewGuid();
        var location = new NativeLibraryLocations(Path.Combine(owner, "config.yaml"), NativeReplicaProvisioning.CatalogPath(owner, key, catalog), root);
        var entry = new NativeReplicaBaselineEntry(Guid.NewGuid(), null,
            new NativeEntityRecord(NativeEntityKind.Item, 1, "Fixture", "", "", "", null, path, "", 0, 0, 0, 0, "", []));
        var intent = new NativeReplicaProvisioningIntent(1, key, catalog, MediaDigest([12]), 0, owner, location, [entry]);
        return new(intent, NativeReplicaProvisioning.ComputeDigest(intent));
    }

    private static string MediaDigest(byte[] content) => Convert.ToHexString(SHA256.HashData(content));

    private sealed record MediaEndpoints(X509Certificate2 SenderCertificate, X509Certificate2 ReceiverCertificate,
        DirectPeerAgreementJournal SenderJournal, DirectPeerAgreementJournal ReceiverJournal, DirectPeerPublicIdentity Sender, DirectPeerPublicIdentity Receiver);

    private sealed class NativeMediaSourceFixture(string root, DirectNativeMediaRequest approved, NativeApprovedReplicaMedia media, MediaEndpoints endpoints)
        : IDirectNativeMediaSource
    {
        private volatile bool live = true;

        internal bool Live { get => live; set => live = value; }

        public Task<DirectNativeMediaSourceAdmission?> ReadAsync(DirectNativeMediaRequest request, string? expectedManifestDigest,
            DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token) => Task.FromResult<DirectNativeMediaSourceAdmission?>(
            Matches(request, expectedManifestDigest, local, recipient) ? new(root, media) : null);

        public Task<bool> AllowsAsync(DirectNativeMediaRequest request, string approvedManifestDigest, string approvedRoot,
            DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token) => Task.FromResult(
            string.Equals(approvedRoot, root, StringComparison.Ordinal) && Matches(request, approvedManifestDigest, local, recipient));

        private bool Matches(DirectNativeMediaRequest request, string? digest, DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient) =>
            Live && request == approved && local.InstanceId == endpoints.Sender.InstanceId && recipient.InstanceId == endpoints.Receiver.InstanceId &&
            (digest is null || string.Equals(digest, media.ApprovedManifestDigest, StringComparison.Ordinal));
    }

    private sealed class NativeMediaReceiverFixture(string root, string checkpointPath, NativeApprovedReplicaMedia media,
        NativeMediaSourceFixture source, MediaEndpoints endpoints) : IDirectNativeMediaReceiver
    {
        internal bool Live { get; set; } = true;
        internal bool InterruptFirstRange { get; init; }

        public Task<bool> AllowsManifestAsync(DirectNativeMediaRequest request, DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer,
            CancellationToken token) => Task.FromResult(Allowed(request, local, peer));

        public Task<Outcome<NativeApprovedReplicaMedia>> AdmitManifestAsync(DirectNativeMediaRequest request, NativeApprovedReplicaMedia approval,
            DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer, CancellationToken token) => Task.FromResult<Outcome<NativeApprovedReplicaMedia>>(
                Allowed(request, local, peer) && string.Equals(approval.ApprovedManifestDigest, media.ApprovedManifestDigest, StringComparison.Ordinal)
                    ? new Outcome<NativeApprovedReplicaMedia>.Success(approval) : new Outcome<NativeApprovedReplicaMedia>.Conflict("fixture-manifest-denied", null));

        public Task<Outcome<DirectNativeMediaFileAdmission>> ReadFileAsync(DirectNativeMediaFileRequest request, DirectPeerPublicIdentity local,
            DirectPeerPublicIdentity peer, CancellationToken token) => Task.FromResult<Outcome<DirectNativeMediaFileAdmission>>(
                Allowed(request, local, peer) ? new Outcome<DirectNativeMediaFileAdmission>.Success(new(root, ReadCheckpoint(request))) :
                new Outcome<DirectNativeMediaFileAdmission>.Conflict("fixture-scope-denied", null));

        public Task<Outcome<NativeReplicaMediaCheckpoint>> SaveCheckpointAsync(DirectNativeMediaFileRequest request, NativeReplicaMediaCheckpoint expected,
            NativeReplicaMediaCheckpoint next, DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer, CancellationToken token)
        {
            if (!Allowed(request, local, peer) || expected != ReadCheckpoint(request))
                return Task.FromResult<Outcome<NativeReplicaMediaCheckpoint>>(new Outcome<NativeReplicaMediaCheckpoint>.Conflict("fixture-checkpoint-denied", null));
            using (var saved = new FileStream(checkpointPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(saved, next, NativeReplicaMediaJson.Default.NativeReplicaMediaCheckpoint);
                saved.Flush(flushToDisk: true);
            }
            if (InterruptFirstRange) source.Live = false;
            return Task.FromResult<Outcome<NativeReplicaMediaCheckpoint>>(new Outcome<NativeReplicaMediaCheckpoint>.Success(next));
        }

        public Task<Outcome<NativeReplicaMediaReadback>> CommitFileAsync(DirectNativeMediaFileRequest request, NativeReplicaMediaCheckpoint expected,
            DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer, Func<string, NativeReplicaMediaReadback> observeOnOwnerLane, CancellationToken token) =>
            Task.FromResult<Outcome<NativeReplicaMediaReadback>>(Allowed(request, local, peer) && expected == ReadCheckpoint(request) ?
                new Outcome<NativeReplicaMediaReadback>.Success(observeOnOwnerLane(root)) : new Outcome<NativeReplicaMediaReadback>.Conflict("fixture-scope-denied", null));

        internal NativeReplicaMediaCheckpoint ReadCheckpoint(DirectNativeMediaFileRequest request) => File.Exists(checkpointPath)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(checkpointPath), NativeReplicaMediaJson.Default.NativeReplicaMediaCheckpoint)!
            : NativeReplicaMedia.Start(request.Key);

        private bool Allowed(DirectNativeMediaFileRequest request, DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer) =>
            Allowed(request.Baseline, local, peer) && media.Manifest.Files.Any(file => file.FileId == request.FileId) &&
            string.Equals(request.ApprovedManifestDigest, media.ApprovedManifestDigest, StringComparison.Ordinal);

        private bool Allowed(DirectNativeMediaRequest request, DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer) =>
            Live && request.Scope == media.Manifest.Scope && local.InstanceId == endpoints.Receiver.InstanceId && peer.InstanceId == endpoints.Sender.InstanceId;
    }
}
