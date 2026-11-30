using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Plays an authorized local source file and replicates exact occurrences after restart.</summary>
    /// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to normal player commands and the shared listening journal.</remarks>
    [Fact]
    public async Task SharedPlaylistPlayback_UsesOwnedFileAndRecordsScopedHistory()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var playlist = Guid.NewGuid();
        var first = Guid.NewGuid();
        var next = Guid.NewGuid();
        var receiverFolder = directory.CreateSubdirectory("scoped-playback-receiver");
        var receiverLibrary = Guid.NewGuid();
        var sourceSettings = await PrepareBaselineStoreAsync(directory, library, [BaselineTrack(track, "Shared track"),
            new(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, playlist, new ReplicaPlaylist("Playback fixture", 1, [new(first, track), new(next, track)]))], token);
        var receiverSettings = await PrepareBaselineStoreAsync(receiverFolder, receiverLibrary, [BaselineTrack(track, "Private track")], token);
        var ownedPath = await WriteMediaAsync(sourceSettings.MusicRoot, 1);
        await WriteMediaAsync(receiverSettings.MusicRoot, 2);

        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var receiverVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        var initialOutput = new SharedFileOutput();
        var targetOutput = new SharedFileOutput();
        await using var source = CreateDesktop(sourceVault, output: initialOutput);
        await using var receiver = CreateDesktop(receiverVault, receiverFolder, receiverLibrary, targetOutput);
        var started = Success(await source.StartAsync(token));
        var joined = Success(await receiver.StartAsync(token));
        var left = Assert.IsAssignableFrom<IRequestDispatcher>(started.Workspace);
        var right = Assert.IsAssignableFrom<IRequestDispatcher>(joined.Workspace);
        var session = Assert.IsType<Guid>(started.PlaybackSessionId);
        var receiverSession = Assert.IsType<Guid>(joined.PlaybackSessionId);
        var (agreement, author) = await StartAuthoringPairAsync(left, right, token);
        var localScope = Request() with { DirectCatalog = new(agreement, library) };
        var receiverCatalog = Assert.IsType<Guid>((await ReadAsync(right, token)).Agreements.Single().LocalCatalogId);
        var receiverScope = Request() with { DirectCatalog = new(agreement, receiverCatalog) };

        var localQueue = await ReadPublishedPlaylistAsync(left, localScope, playlist, token);
        var remoteQueue = await ReadPublishedPlaylistAsync(right, receiverScope, playlist, token);
        Success(await right.SendAsync(new CueDeck(receiverSession, DeckId.A, track), Command(), token));
        Success(await left.SendAsync(new LoadPlaylistQueue(session, playlist, localQueue.Version.Revision), new(localScope, Guid.NewGuid()), token));
        Success(await right.SendAsync(new LoadPlaylistQueue(receiverSession, playlist, remoteQueue.Version.Revision), new(receiverScope, Guid.NewGuid()), token));
        var changesBefore = targetOutput.Mutations;
        var seekPrivate = await right.SendAsync(new Seek(receiverSession, track, TimeSpan.FromSeconds(2), DeckId.A), Scoped(receiverScope), token);
        var playPrivate = await right.SendAsync(new Transport(receiverSession, TransportAction.Play, DeckId.A), Scoped(receiverScope), token);
        var pausePrivate = await right.SendAsync(new Transport(receiverSession, TransportAction.Pause), Scoped(receiverScope), token);
        var stopPrivate = await right.SendAsync(new Transport(receiverSession, TransportAction.Stop, DeckId.A), Scoped(receiverScope), token);
        DirectPeerSharedPlaybackAssertions.VerifyDeckFence(new(Fence(seekPrivate), Fence(playPrivate), Fence(pausePrivate), Fence(stopPrivate),
            targetOutput.Mutations - changesBefore));
        var missing = Assert.IsType<Outcome<PlaybackState>.DependencyFailure>(await right.SendAsync(new PlayQueueEntry(receiverSession, first), Command(), token));

        var playing = Success(await left.SendAsync(new Transport(session, TransportAction.Play), Scoped(localScope), token));
        Assert.Equal(first, playing.ActiveQueueEntryId);
        Assert.Equal(TransportStatus.Playing, playing.Status);
        var firstPlay = Assert.Single(await HistoryAsync(left, localScope)).PlayId;
        Success(await left.SendAsync(new Transport(session, TransportAction.Pause), Command(), token));
        Success(await left.SendAsync(new Transport(session, TransportAction.Play), Command(), token));
        Assert.Equal(firstPlay, Assert.Single(await HistoryAsync(left, localScope)).PlayId);
        var seek = Success(await left.SendAsync(new Seek(session, track, TimeSpan.FromSeconds(13), DeckId.A), Scoped(localScope), token));
        Assert.Equal(TimeSpan.FromSeconds(13), seek.Position);
        var restart = Success(await left.QueryAsync(new GetPreference(PlaybackPreferences.ResumeAfterRestart), Request(), token));
        Success(await left.SendAsync(new SetLocalOverride(restart.Key, new PreferenceValue.Flag(true), restart.Revision), Command(), token));
        await WhenCheckpointAsync(right, agreement, author, cursor => cursor.ReceivedThrough == 1, token);
        await source.DisposeAsync();

        var restartedOutput = new SharedFileOutput();
        await using var reopened = CreateDesktop(sourceVault, output: restartedOutput);
        var restored = await OpenAsync(reopened, token);
        var resumed = Success(await restored.QueryAsync(new GetPlaybackState(session), Request(), token));
        Assert.Equal(first, resumed.ActiveQueueEntryId);
        Assert.Equal(TransportStatus.Playing, resumed.Status);
        Assert.Equal(firstPlay, Assert.Single(await HistoryAsync(restored, localScope)).PlayId);
        var advanced = Success(await restored.SendAsync(new Transport(session, TransportAction.Next), Command(), token));
        Assert.Equal(next, advanced.ActiveQueueEntryId);
        var plays = await HistoryAsync(restored, localScope);
        var nextPlay = Assert.Single(plays, play => play.PlayId != firstPlay).PlayId;
        var privatePlays = await HistoryAsync(restored, Request());
        await WhenCheckpointAsync(right, agreement, author, cursor => cursor.ReceivedThrough == 2, token);
        var peerPlays = await HistoryAsync(right, receiverScope);
        await reopened.DisposeAsync();
        using var store = LiteDbDesktopPlaylistStore.Open(sourceSettings.DatabasePath, allowCreate: false);
        var checkpoint = Success(await store.ReadCheckpointAsync(session, token));
        var prepared = initialOutput.Files.Concat(restartedOutput.Files).ToArray();
        DirectPeerSharedPlaybackAssertions.Verify(new(prepared.Select(item => item.Path).ToArray(), prepared.Select(item => item.Position).ToArray(),
            plays.Select(play => play.PlayId).ToArray(), privatePlays.Select(play => play.PlayId).ToArray(), peerPlays.Select(play => play.PlayId).ToArray(),
            checkpoint?.ActivePlay?.PlayId, missing.Code, targetOutput.Mutations - changesBefore), ownedPath, firstPlay, nextPlay);

        static string? Fence(Outcome<PlaybackState> outcome) => (outcome as Outcome<PlaybackState>.Conflict)?.Code;
        static CommandContext Scoped(RequestContext scope) => new(scope, Guid.NewGuid());

        async Task<RecordedPlay[]> HistoryAsync(IRequestDispatcher bus, RequestContext scope) =>
            Success(await bus.QueryAsync(new GetListeningHistory(10), scope, token)).ToArray();

        async Task<string> WriteMediaAsync(string root, byte sentinel)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "test")).FullName, "clip.flac");
            await File.WriteAllBytesAsync(path, [sentinel], token);
            return path;
        }
    }

    /// <summary>Observes file operations while the real startup, catalog and history routes run.</summary>
    /// <remarks>2026-11-30: Detect private fallback for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    private sealed class SharedFileOutput : IDesktopPlaybackOutput, IPlaybackFileTarget, IPlaybackMixTarget
    {
        private readonly PluginWorkerIntegrationTests.TestPlaybackOutput inner = new();
        internal List<(string Path, TimeSpan Position)> Files { get; } = [];
        internal int Mutations { get; private set; }

        public Task<Outcome<DeckState>> PrepareFileAsync(DeckId deck, Guid track, string path, TimeSpan position, TransportStatus status,
            CancellationToken token)
        {
            Assert.True(File.Exists(path));
            Files.Add((path, position));
            Mutations++;
            return inner.ChangeAsync(deck, track, position, status, token);
        }

        public Task<Outcome<DeckState>> ChangeAsync(DeckId deck, Guid track, TimeSpan? startPosition, TransportStatus status, CancellationToken token)
        {
            Mutations++;
            return inner.ChangeAsync(deck, track, startPosition, status, token);
        }

        public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid track, CancellationToken token) => inner.ReadAsync(deck, track, token);

        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid track, TimeSpan position, CancellationToken token)
        {
            Mutations++;
            return inner.SeekAsync(deck, track, position, token);
        }

        public Task<Outcome<bool>> ApplyMixAsync(PlaybackMixSettings settings, bool abandonAutomaticFade, CancellationToken cancellationToken) =>
            Task.FromResult<Outcome<bool>>(new Outcome<bool>.Success(true));

        public void Dispose() => inner.Dispose();
    }
}
