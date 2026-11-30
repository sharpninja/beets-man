using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.DirectPeerAudioStageAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Persists flushed audio offsets under the exact reviewed version and denies new bytes after revocation.</summary>
    /// <remarks>2026-11-30: Exercise real LiteDB receiver admission and recovery for TEST-PEERSYNC-001.</remarks>
    [Fact]
    public async Task ReceivedAudioJournalRetainsAuthorizedPrefixAcrossRestartAndRevocation()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var root = Guid.NewGuid();
        var personal = Guid.NewGuid();
        var receiverDirectory = directory.CreateSubdirectory("audio-receiver");
        await PrepareBaselineStoreAsync(directory, library, [BaselineTrack(track, "Offered track")], token);
        var receiverSettings = await PrepareBaselineStoreAsync(receiverDirectory, personal, [BaselineTrack(Guid.NewGuid(), "Personal track")], token);
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var receiverVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault);
        await using var receiver = CreateDesktop(receiverVault, receiverDirectory, personal);
        var (agreement, author) = await StartAuthoringPairAsync(await OpenAsync(source, token), await OpenAsync(receiver, token), token,
            DirectPeerDirections.InitiatorToResponder, root);
        await receiver.DisposeAsync();

        var part = Path.Combine(receiverDirectory.FullName, "private.part");
        DirectPeerIncomingAudio offer;
        DirectPeerPublicIdentity peer;
        string terms;
        DirectPeerAudioOffset accepted;
        bool changedRejected, wrongRootRejected;
        using (var store = LiteDbDesktopPlaylistStore.Open(receiverSettings.DatabasePath, allowCreate: false))
        await using (var file = OpenPart())
        {
            var saved = Success(await ((IWriteUnitOfWork<IDirectPeerRecordRepository>)store).ExecuteAsync(repository =>
            {
                var consent = Assert.IsType<DirectPeerAgreementState>(repository.Find(agreement));
                var manifest = repository.ReadBaseline(agreement)!.Manifest!;
                var edition = repository.FindBaselineVersion(manifest, new(CatalogEntityKind.Track, track))!.Id;
                return new Outcome<(DirectPeerPublicIdentity, string, DirectPeerVersionId)>.Success((consent.Transcript.Initiator, consent.TermsDigest, edition));
            }, token));
            (peer, terms, var version) = saved;
            Assert.Equal(author, peer.InstanceId);
            offer = new(agreement, Guid.NewGuid(), library, author, track, version, root, "test/clip.flac", new(Expected.Length, Digest(Expected)));
            accepted = Success(await store.ReceiveDirectPeerAudioAsync(offer, peer, terms, file, Ranges, token));
            var changed = offer with { Content = offer.Content with { Digest = Digest([99]) } };
            changedRejected = await store.ReceiveDirectPeerAudioAsync(changed, peer, terms, file, Ranges, token) is
                Outcome<DirectPeerAudioOffset>.Conflict { Code: "direct-peer-audio-offer-changed" };
            wrongRootRejected = await store.ReceiveDirectPeerAudioAsync(offer with { ReceivingRootId = Guid.NewGuid() }, peer, terms, file, Ranges, token) is
                Outcome<DirectPeerAudioOffset>.Invalid { Issues: [{ Code: "direct-peer-audio-authority-unavailable" }] };
        }

        DirectPeerAudioOffset reopened;
        using (var store = LiteDbDesktopPlaylistStore.Open(receiverSettings.DatabasePath, allowCreate: false))
        await using (var file = OpenPart())
            reopened = Success(await store.ReceiveDirectPeerAudioAsync(offer, peer, terms, file, Ranges, token));

        await using (var restored = CreateDesktop(receiverVault, receiverDirectory, personal))
        {
            var commands = await OpenAsync(restored, token);
            var current = (await ReadAsync(commands, token)).Agreements.Single(item => item.AgreementId == agreement);
            Success(await commands.SendAsync(new RevokeDirectPeerAgreement(agreement, current.Revision), Command(), token));
        }

        using var after = LiteDbDesktopPlaylistStore.Open(receiverSettings.DatabasePath, allowCreate: false);
        await using var remaining = OpenPart();
        var revoked = await after.ReceiveDirectPeerAudioAsync(offer, peer, terms, remaining, Ranges, token) is
            Outcome<DirectPeerAudioOffset>.Invalid { Issues: [{ Code: "direct-peer-audio-authority-unavailable" }] };
        VerifyJournal(new(reopened == accepted, changedRejected, wrongRootRejected, reopened.VerifiedBytes, reopened.PrefixDigest,
            revoked, remaining.Length), Digest(Expected[..3]));

        FileStream OpenPart() => new(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, useAsync: true);
    }

    private static async IAsyncEnumerable<DirectPeerAudioRange> Ranges(DirectPeerAudioOffset checkpoint)
    {
        await Task.CompletedTask;
        if (checkpoint.VerifiedBytes == 0)
            yield return new(0, [.. Expected[..3]], Digest(Expected[..3]));
    }

    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
}
