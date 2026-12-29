using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class PLAYERAcceptanceTests
{
    /// <summary>Exercises distinct manual and saved playlist order and check lifetimes over an actual reopen.</summary>
    /// <remarks>2026-12-29: Bind the mode order and playlist reload witnesses for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task ManualOrderAndChecksSurvivePlaylistLoadsAndRestart()
    {
        var host = Fixture();
        var savedOrder = host.Entries.Select(entry => entry.EntryId).ToArray();
        var firstTrack = host.Entries[0].TrackId;
        var nextTrack = host.Entries[1].TrackId;
        ImmutableArray<QueueEntry> originalManual;
        using (var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, true))
        {
            var (_, dispatcher) = Open(store, host, initialAutoSave: true);
            var start = await Send(dispatcher, new EnqueueTracks(session, [nextTrack, firstTrack, firstTrack], EnqueueMode.Append));
            var marked = await Send(dispatcher,
                new SetQueueOccurrenceCheck(session, start.Queue.Entries[1].EntryId, start.Queue.QueueRevision, false));
            originalManual = marked.Queue.Entries;

            var loaded = await Send(dispatcher, new LoadPlaylistQueue(session, host.Version.PlaylistId, host.Version.Revision));
            Assert.Equal(savedOrder, loaded.Queue.Entries.Select(entry => entry.EntryId));
            var edited = await Send(dispatcher,
                new SetQueueOccurrenceCheck(session, savedOrder[0], loaded.Queue.QueueRevision, false));
            Assert.False(edited.Queue.Entries[0].IsChecked);
            Assert.Equal(TransportStatus.Stopped, edited.Status);
            Assert.Equal(0, host.Writes);
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(DatabasePath, false);
        var (_, next) = Open(reopened, host, initialAutoSave: true);
        var restored = Assert.IsType<Outcome<PlaybackState>.Success>(
            await next.QueryAsync(new GetPlaybackState(session), new(Guid.NewGuid(), origin), Token)).Value;
        Assert.Equal(savedOrder, restored.Queue.Entries.Select(entry => entry.EntryId));
        Assert.All(restored.Queue.Entries, entry => Assert.True(entry.IsChecked));
        var manual = await Send(next, new ReturnToManualQueue(session, restored.Queue.QueueRevision));
        Assert.Null(manual.Queue.BackingPlaylist);
        Assert.Equal(originalManual.AsEnumerable(), manual.Queue.Entries.AsEnumerable());
        Assert.Equal(TransportStatus.Stopped, manual.Status);

        var playlist = await Send(next, new LoadPlaylistQueue(session, host.Version.PlaylistId, host.Version.Revision));
        Assert.Equal(savedOrder, playlist.Queue.Entries.Select(entry => entry.EntryId));
        Assert.All(playlist.Queue.Entries, entry => Assert.True(entry.IsChecked));
        Assert.Equal(0, host.Writes);
        Assert.Equal(savedOrder, host.Entries.Select(entry => entry.EntryId));
    }
}
