using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.DirectPeerAudioStageAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Publishes authorized files, preserves conflicting bytes, and plays the exact received path.</summary>
    /// <remarks>2026-11-30: Exercise receiving publication and playback for TEST-PEERSYNC-001.</remarks>
    [Fact]
    public async Task VerifiedAudioPublicationPreservesTheDestinationAndReplaysItsReceipt()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var profile = directory.CreateSubdirectory("audio-publication-receiver");
        var root = profile.CreateSubdirectory("Approved");
        var outside = profile.CreateSubdirectory("Outside");
        var group = root.CreateSubdirectory("test");
        Directory.CreateSymbolicLink(Path.Combine(root.FullName, "escape"), outside.FullName);
        var paths = new[] { "test/new.flac", "test/same.flac", "test/conflicting.flac", "escape/unsafe.flac", "test/interrupted.flac" };
        var tracks = paths.Select(TrackAt).ToArray();
        var expectedPath = Path.Combine(group.FullName, "new.flac");
        var conflictingPath = Path.Combine(group.FullName, "conflicting.flac");
        var interruptedPath = Path.Combine(group.FullName, "interrupted.flac");
        await File.WriteAllBytesAsync(Path.Combine(group.FullName, "same.flac"), Expected, token);
        await File.WriteAllBytesAsync(conflictingPath, [77, 55, 33], token);
        await File.WriteAllBytesAsync(interruptedPath, [99], token);
        var playlistId = Guid.NewGuid();
        var occurrence = Guid.NewGuid();
        var receiverLibrary = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var playlist = new CatalogFeedChange(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, playlistId,
            new ReplicaPlaylist("Received files", 1, [new(occurrence, tracks[0].RecordId)]));
        await PrepareBaselineStoreAsync(directory, library, [.. tracks, playlist], token);
        var settings = await PrepareBaselineStoreAsync(profile, receiverLibrary, [BaselineTrack(tracks[0].RecordId, "Private same ID")], token);
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var receiverVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault);
        await using var receiver = CreateDesktop(receiverVault, profile, receiverLibrary);
        var (agreement, _) = await StartAuthoringPairAsync(await OpenAsync(source, token), await OpenAsync(receiver, token), token,
            DirectPeerDirections.InitiatorToResponder, rootId);
        await receiver.DisposeAsync();

        DirectPeerIncomingAudio[] offers;
        DirectPeerPublicIdentity peer;
        string terms;
        bool notComplete, escaped;
        DirectPeerAudioAdmission published;
        DirectPeerAudioAdmission reused;
        using (var store = OpenStore())
        {
            (peer, terms, offers) = Success(await ((IWriteUnitOfWork<IDirectPeerRecordRepository>)store).ExecuteAsync(repository =>
            {
                var consent = Assert.IsType<DirectPeerAgreementState>(repository.Find(agreement));
                var manifest = repository.ReadBaseline(agreement)!.Manifest!;
                var incoming = tracks.Select((track, index) => new DirectPeerIncomingAudio(agreement, Guid.NewGuid(), library, manifest.SourceId,
                    track.RecordId, repository.FindBaselineVersion(manifest, new(track.Kind, track.RecordId))!.Id, rootId, paths[index],
                    new(Expected.Length, Digest(Expected)))).ToArray();
                return new Outcome<(DirectPeerPublicIdentity, string, DirectPeerIncomingAudio[])>.Success((consent.Transcript.Initiator,
                    consent.TermsDigest, incoming));
            }, token));
            await using (var unread = OpenStage(offers[0]))
            {
                Success(await store.ReceiveDirectPeerAudioAsync(offers[0], peer, terms, unread, NoRanges, token));
                notComplete = await store.PublishDirectPeerAudioAsync(offers[0], peer, terms, root.FullName, unread, token) is
                    Outcome<DirectPeerAudioAdmission>.Invalid { Issues: [{ Code: "direct-peer-audio-stage-incomplete" }] } && !File.Exists(expectedPath);
            }
            published = Success(await StageAndPublishAsync(store, offers[0]));
            Assert.Equal(DirectPeerAudioStatus.Available, published.Status);
            reused = Success(await StageAndPublishAsync(store, offers[1], stageBytes: false));
            Assert.Equal(DirectPeerAudioStatus.DestinationConflict, Success(await StageAndPublishAsync(store, offers[2])).Status);
            escaped = await StageAndPublishAsync(store, offers[3]) is Outcome<DirectPeerAudioAdmission>.Invalid && !outside.EnumerateFiles().Any();
            Assert.Equal(DirectPeerAudioStatus.DestinationConflict, Success(await StageAndPublishAsync(store, offers[4])).Status);
        }

        // Mirror the exact final bytes left by a process that stopped before storing the available receipt.
        await File.WriteAllBytesAsync(interruptedPath, Expected, token);
        bool replayed;
        using (var reopened = OpenStore())
        {
            await using var staged = OpenStage(offers[0]);
            replayed = Success(await reopened.PublishDirectPeerAudioAsync(offers[0], peer, terms, root.FullName, staged, token)) == published;
            await using var interrupted = OpenStage(offers[4]);
            var resumed = Success(await reopened.PublishDirectPeerAudioAsync(offers[4], peer, terms, root.FullName, interrupted, token));
            Assert.Equal(DirectPeerAudioStatus.Existing, resumed.Status);
            Assert.Equal(Expected.Length, resumed.VerifiedBytes);
        }

        var output = new SharedFileOutput();
        await using (var playing = CreateDesktop(receiverVault, profile, receiverLibrary, output))
        {
            var running = Success(await playing.StartAsync(token));
            var commands = Assert.IsAssignableFrom<IRequestDispatcher>(running.Workspace);
            var session = Assert.IsType<Guid>(running.PlaybackSessionId);
            var consent = (await ReadAsync(commands, token)).Agreements.Single(item => item.AgreementId == agreement);
            var scope = Request() with { DirectCatalog = new(agreement, consent.LocalCatalogId!.Value) };
            var saved = await ReadPublishedPlaylistAsync(commands, scope, playlistId, token);
            Success(await commands.SendAsync(new LoadPlaylistQueue(session, playlistId, saved.Version.Revision), new(scope, Guid.NewGuid()), token));
            var played = Success(await commands.SendAsync(new PlayQueueEntry(session, occurrence), new(scope, Guid.NewGuid()), token));
            Assert.Equal(TransportStatus.Playing, played.Status);
            Assert.Equal(expectedPath, Assert.Single(output.Files).Path);
            Success(await commands.SendAsync(new RevokeDirectPeerAgreement(agreement, consent.Revision), Command(), token));
            var retainedPlay = Success(await commands.SendAsync(new PlayQueueEntry(session, occurrence), new(scope, Guid.NewGuid()), token));
            Assert.Equal(TransportStatus.Playing, retainedPlay.Status);
            Assert.Equal(expectedPath, output.Files[^1].Path);
        }

        using var after = OpenStore();
        await using var retained = OpenStage(offers[0]);
        var revoked = await after.PublishDirectPeerAudioAsync(offers[0], peer, terms, root.FullName, retained, token) is
            Outcome<DirectPeerAudioAdmission>.Invalid { Issues: [{ Code: "direct-peer-audio-authority-unavailable" }] };
        VerifyPublication(new(await File.ReadAllBytesAsync(expectedPath, token), await File.ReadAllBytesAsync(conflictingPath, token),
            reused.Status == DirectPeerAudioStatus.Existing, replayed, File.Exists(expectedPath) && retained.Length == Expected.Length,
            escaped, notComplete, revoked));

        LiteDbDesktopPlaylistStore OpenStore() => LiteDbDesktopPlaylistStore.Open(settings.DatabasePath, allowCreate: false);
        FileStream OpenStage(DirectPeerIncomingAudio offer) => new(Path.Combine(profile.FullName, $"{offer.TransferId:N}.part"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        async Task<Outcome<DirectPeerAudioAdmission>> StageAndPublishAsync(LiteDbDesktopPlaylistStore store, DirectPeerIncomingAudio offer,
            bool stageBytes = true)
        {
            await using var staged = OpenStage(offer);
            Success(await store.ReceiveDirectPeerAudioAsync(offer, peer, terms, staged, stageBytes ? EntireFile : NoRanges, token));
            return await store.PublishDirectPeerAudioAsync(offer, peer, terms, root.FullName, staged, token);
        }
    }

    private static CatalogFeedChange TrackAt(string path)
    {
        var track = BaselineTrack(Guid.NewGuid(), path);
        return track with { Entity = ((ReplicaTrack)track.Entity!) with { RelativePath = path } };
    }

    private static async IAsyncEnumerable<DirectPeerAudioRange> EntireFile(DirectPeerAudioOffset offset)
    {
        await Task.CompletedTask;
        if (offset.VerifiedBytes == 0)
            yield return new(0, [.. Expected], Digest(Expected));
    }

    private static async IAsyncEnumerable<DirectPeerAudioRange> NoRanges(DirectPeerAudioOffset _)
    {
        await Task.CompletedTask;
        yield break;
    }
}
