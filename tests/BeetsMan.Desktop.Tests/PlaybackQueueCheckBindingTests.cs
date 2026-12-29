using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using Xunit;
using static BeetsMan.Desktop.Tests.PlaybackTransportAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class PLAYERAcceptanceTests
{
    /// <summary>Binds the queue eligibility and restart observations to the production playback dispatcher.</summary>
    /// <remarks>2026-12-29: Bind the proven eligibility and repeated-occurrence assertions for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task QueueChecksSkipExactOccurrencesAndStopWithoutReordering()
    {
        var store = new Checkpoints();
        var deck = new TransportTarget();
        var dispatcher = Dispatch(deck, store);
        var queued = await Send(dispatcher, new EnqueueTracks(Session, [FirstTrack, FirstTrack, SecondTrack], EnqueueMode.Append));
        var entries = queued.Queue.Entries;
        var originalOrder = entries.Select(entry => entry.EntryId).ToArray();

        var selected = await Send(dispatcher, new SetQueueOccurrenceCheck(Session, entries[1].EntryId, queued.Queue.QueueRevision, false));
        Assert.Equal([true, false, true], selected.Queue.Entries.Select(entry => entry.IsChecked));
        Assert.Empty(deck.Calls);
        var rejected = await dispatcher.SendAsync(new SetQueueOccurrenceCheck(Session, entries[0].EntryId, queued.Queue.QueueRevision, false),
            new(context, Guid.NewGuid()), Token);
        Assert.IsType<Outcome<PlaybackState>.Conflict>(rejected);
        Assert.Empty(deck.Calls);

        var playing = await Send(dispatcher, new Transport(Session, TransportAction.Play));
        Assert.Equal(entries[0].EntryId, playing.ActiveQueueEntryId);
        var advanced = await Send(dispatcher, new Transport(Session, TransportAction.Next));
        Assert.Equal(entries[2].EntryId, advanced.ActiveQueueEntryId);
        var playingUnchecked = await Send(dispatcher, new SetQueueOccurrenceCheck(Session, entries[2].EntryId, advanced.Queue.QueueRevision, false));
        Assert.Equal(TransportStatus.Playing, playingUnchecked.Status);
        Assert.Equal(entries[2].EntryId, playingUnchecked.ActiveQueueEntryId);
        Assert.Equal(2, deck.Calls.Count);

        var stopped = await Send(dispatcher, new SetQueueOccurrenceCheck(Session, entries[0].EntryId, playingUnchecked.Queue.QueueRevision, false));
        Assert.Equal(TransportStatus.Stopped, stopped.Status);
        Assert.Equal(originalOrder, stopped.Queue.Entries.Select(entry => entry.EntryId));
        Assert.All(stopped.Queue.Entries, entry => Assert.False(entry.IsChecked));
        Assert.Equal(TransportStatus.Stopped, deck.Calls[^1].Status);

        var reopenedDeck = new TransportTarget();
        var reopened = Dispatch(reopenedDeck, store);
        var loaded = StateOf(await reopened.QueryAsync(new GetPlaybackState(Session), context, Token));
        Assert.Equal(originalOrder, loaded.Queue.Entries.Select(entry => entry.EntryId));
        Assert.All(loaded.Queue.Entries, entry => Assert.False(entry.IsChecked));
        Assert.Empty(reopenedDeck.Calls);
        var rechecked = await Send(reopened, new SetQueueOccurrenceCheck(Session, entries[1].EntryId, loaded.Queue.QueueRevision, true));
        Assert.Equal([false, true, false], rechecked.Queue.Entries.Select(entry => entry.IsChecked));
        Assert.Empty(reopenedDeck.Calls);
        var started = await Send(reopened, new Transport(Session, TransportAction.Play));
        Assert.Equal(entries[1].EntryId, started.ActiveQueueEntryId);
        Assert.Single(reopenedDeck.Calls);
    }
}
