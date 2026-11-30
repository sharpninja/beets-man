using System.Net;
using System.Net.Sockets;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static BeetsMan.Testing.DirectPeerAudioStageAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Proves pinned audio transfer resumes from the persisted range after the client and its store close.</summary>
    /// <remarks>2026-11-30: Exercise the authenticated listener, real journal and staged file for TEST-PEERSYNC-001.</remarks>
    [Fact]
    public async Task PinnedAudioTransferResumesAfterChangingAndRestoringSourceBytes()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var trackId = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var personal = Guid.NewGuid();
        var profile = directory.CreateSubdirectory("audio-wire-receiver");
        var leftSettings = await PrepareBaselineStoreAsync(directory, library, [BaselineTrack(trackId, "Offered track")], token);
        var rightSettings = await PrepareBaselineStoreAsync(profile, personal, [BaselineTrack(Guid.NewGuid(), "Personal track")], token);
        var music = Directory.CreateDirectory(Path.Combine(leftSettings.MusicRoot, "test"));
        var media = Path.Combine(music.FullName, "clip.flac");
        var bytes = Enumerable.Range(0, 70 * 1024).Select(index => (byte)(index % 251)).ToArray();
        await File.WriteAllBytesAsync(media, bytes, token);

        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var receiverVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault);
        await using var receiver = CreateDesktop(receiverVault, profile, personal);
        var (agreement, _) = await StartAuthoringPairAsync(await OpenAsync(source, token), await OpenAsync(receiver, token), token,
            DirectPeerDirections.InitiatorToResponder, rootId);
        await receiver.DisposeAsync();

        var clock = TimeProvider.System;
        var index = new DirectPeerDiscoveryIndex(clock);
        await using var observer = DirectPeerLanDiscovery.Start($"Audio probe {Guid.NewGuid():N}", 17843, index, clock, NullLogger.Instance);
        var route = await WaitForAsync(() => index.Read(true, 1).Candidates
            .Where(candidate => string.Equals(candidate.DisplayName, Environment.MachineName, StringComparison.Ordinal))
            .Select(candidate => index.Resolve(candidate.Id, candidate.Revision)).OfType<Outcome<DirectPeerAdvertisement>.Success>()
            .Select(result => result.Value).FirstOrDefault(), token);

        var stage = Path.Combine(profile.FullName, "wire-transfer.part");
        var destination = profile.CreateSubdirectory("Approved").FullName;
        DirectPeerAudioPull pull;
        DirectPeerPublicIdentity peer;
        long firstOffset;
        bool stale, wrongDigest, wrongScope;
        using (var store = OpenReceiver())
        {
            var binding = Success(await ((IWriteUnitOfWork<IDirectPeerRecordRepository>)store).ExecuteAsync(repository =>
            {
                var consent = Assert.IsType<DirectPeerAgreementState>(repository.Find(agreement));
                var manifest = repository.ReadBaseline(agreement)!.Manifest!;
                var version = repository.FindBaselineVersion(manifest, new(CatalogEntityKind.Track, trackId))!.Id;
                return new Outcome<(DirectPeerPublicIdentity Peer, DirectPeerAudioDescribe Request)>.Success((consent.Transcript.Initiator,
                    new(agreement, consent.TermsDigest, trackId, version)));
            }, token));
            peer = binding.Peer;
            pull = new(binding.Request, Guid.NewGuid(), library, rootId, "test/clip.flac");

            stale = await WithSessionAsync(store, peer, async session => await Assert.ThrowsAsync<InvalidDataException>(() =>
                session.DescribeAudioAsync(pull.Describe with { Version = new(peer.InstanceId, Guid.NewGuid()) }, token)) is not null);
            wrongScope = await WithSessionAsync(store, peer, async session => await Assert.ThrowsAsync<InvalidDataException>(() =>
                session.DescribeAudioAsync(pull.Describe with { AgreementId = Guid.NewGuid() }, token)) is not null);
            wrongDigest = await WithSessionAsync(store, peer, async session =>
            {
                var offer = await session.DescribeAudioAsync(pull.Describe, token);
                await using var windows = session.ReadAudioAsync(agreement, offer with { Digest = Digest([99]) }, 0, token).GetAsyncEnumerator(token);
                return await Assert.ThrowsAsync<InvalidDataException>(async () => { _ = await windows.MoveNextAsync(); }) is not null;
            });
            firstOffset = await WithSessionAsync(store, peer, async session =>
            {
                var offer = await session.DescribeAudioAsync(pull.Describe, token);
                Assert.Equal(new(bytes.Length, Digest(bytes)), offer);
                await using var file = OpenStage();
                var progress = Success(await store.ReceiveDirectPeerAudioAsync(pull.Bind(peer.InstanceId, offer), peer, pull.Describe.ScopeDigest, file,
                    checkpoint => FirstRangeAsync(session.ReadAudioAsync(agreement, offer, checkpoint.VerifiedBytes, token)), token));
                return progress.VerifiedBytes;
            });
        }

        var changedBytes = bytes.ToArray();
        changedBytes[^1] ^= 1;
        await ReplaceFixtureBytesAsync(changedBytes);
        bool changed;
        using (var reopened = OpenReceiver())
        await using (var file = OpenStage())
        {
            changed = await WithSessionAsync(reopened, peer, session => session.ReceiveAudioToAsync(pull, reopened, destination, file, token)) is
                Outcome<DirectPeerAudioAdmission>.Conflict { Code: "direct-peer-audio-offer-changed" };
            Assert.Equal(firstOffset, file.Length);
        }

        await ReplaceFixtureBytesAsync(bytes);
        using var completedStore = OpenReceiver();
        await using var completedFile = OpenStage();
        var completed = Success(await WithSessionAsync(completedStore, peer,
            session => session.ReceiveAudioToAsync(pull, completedStore, destination, completedFile, token)));
        Assert.Equal(DirectPeerAudioStatus.Available, completed.Status);
        Assert.Equal(bytes.Length, completedFile.Length);
        var received = await File.ReadAllBytesAsync(Path.Combine(destination, "test", "clip.flac"), token);
        VerifyWire(new(firstOffset, completed.VerifiedBytes, received, stale, changed, wrongDigest, wrongScope), bytes);

        LiteDbDesktopPlaylistStore OpenReceiver() => LiteDbDesktopPlaylistStore.Open(rightSettings.DatabasePath, allowCreate: false);
        FileStream OpenStage() => new(stage, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, useAsync: true);

        async Task<T> WithSessionAsync<T>(LiteDbDesktopPlaylistStore store, DirectPeerPublicIdentity expected,
            Func<DirectPeerPairingSession, Task<T>> use)
        {
            var authority = new DirectPeerAgreementJournal(store, clock);
            using var lease = Success(await new DirectPeerIdentityService(store.StoreId, store, receiverVault, clock).OpenAsync(token));
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Parse(route.Address), route.Port, token);
            await using var channel = await DirectPeerControlChannel.ConnectAsync(client.GetStream(), lease.Certificate, expected.SubjectPublicKeyInfo, clock, token);
            return await use(await DirectPeerPairingSession.OpenAsync(channel, authority, lease.Identity, expected, token));
        }

        async Task ReplaceFixtureBytesAsync(byte[] content)
        {
            await using var exclusive = await WaitForAsync(() =>
            {
                try { return new FileStream(media, FileMode.Open, FileAccess.Write, FileShare.None, 4096, useAsync: true); }
                catch (IOException) { return null; }
            }, token);
            await exclusive.WriteAsync(content, token);
        }
    }

    private static async IAsyncEnumerable<DirectPeerAudioRange> FirstRangeAsync(IAsyncEnumerable<DirectPeerAudioRange> ranges)
    {
        await foreach (var range in ranges)
        {
            yield return range;
            yield break;
        }
    }
}
