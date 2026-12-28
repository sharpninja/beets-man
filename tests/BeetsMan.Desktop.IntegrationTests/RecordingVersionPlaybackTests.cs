using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises production queue playback and its explicit recording fallback through the public dispatcher.</summary>
/// <remarks>2026-12-27: Bind queue identity and reversible fallback to TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
public sealed partial class RecordingVersionPlaybackTests
{
    /// <summary>Plays one exact alternative and requires a still-valid fallback before changing the active occurrence.</summary>
    [Fact]
    public async Task ExactVersionAndFallbackRetainTheOriginalQueueOccurrence()
    {
        var token = TestContext.Current.CancellationToken;
        var subject = Guid.NewGuid();
        var alternate = Guid.NewGuid();
        var first = new QueueEntry(Guid.NewGuid(), subject);
        var second = new QueueEntry(Guid.NewGuid(), subject);
        var session = Guid.NewGuid();
        var scope = new RecordingCatalogScope(Guid.NewGuid(), Guid.NewGuid());
        var folder = Directory.CreateTempSubdirectory("beets-recording-transport-");
        try
        {
            var path = Path.Combine(folder.FullName, "alternate.wav");
            var source = new RecordingSource(scope, subject, alternate, folder.FullName);
            var output = new RecordingOutput();
            var handlers = new PlaybackSessionHandlers(new(session, 0, new(0, [first, second], false),
                PlaybackCapabilities.Transport, TransportStatus.Stopped), DeckId.A, output, recordingSources: source);
            var dispatcher = handlers.Register(new()).Build();
            var selected = await SendAsync(new PlayRecordingVersion(session, second.EntryId, alternate));
            Assert.Equal(second.EntryId, selected.ActiveQueueEntryId);
            Assert.Equal(subject, selected.ActiveTrackId);
            Assert.Equal(alternate, selected.Recording?.SelectedTrackId);
            Assert.Equal(path, Assert.Single(output.Preparations).Path);

            await SendAsync(new SetRecordingMode(session, RecordingSelectionMode.Karaoke));
            var offered = await SendAsync(new PlayQueueEntry(session, first.EntryId));
            Assert.Equal(second.EntryId, offered.ActiveQueueEntryId);
            Assert.Equal("mode-unavailable", offered.Recording?.Reason);
            var offer = Assert.IsType<Guid>(offered.Recording?.OfferId);
            source.OriginalAvailable = false;
            var expired = await SendAsync(new DecideRecordingFallback(session, offer, true));
            Assert.Equal(second.EntryId, expired.ActiveQueueEntryId);
            Assert.Equal("recording-unavailable", expired.Recording?.Reason);
            Assert.Single(output.Preparations);

            source.OriginalAvailable = true;
            var refreshed = await SendAsync(new PlayQueueEntry(session, first.EntryId));
            var accepted = await SendAsync(new DecideRecordingFallback(session, Assert.IsType<Guid>(refreshed.Recording?.OfferId), true));
            Assert.Equal(first.EntryId, accepted.ActiveQueueEntryId);
            Assert.Equal(subject, accepted.Recording?.SelectedTrackId);
            Assert.True(accepted.Queue.Entries.SequenceEqual([first, second]));
            Assert.Equal(2, output.Preparations.Count);

            async Task<PlaybackState> SendAsync(ICommand<PlaybackState> command) =>
                Assert.IsType<Outcome<PlaybackState>.Success>(await dispatcher.SendAsync(command,
                    new(new(Guid.NewGuid(), null), Guid.NewGuid()), token)).Value;
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Supplies fixed native file observations while using the production resolver.</summary>
    private sealed class RecordingSource(RecordingCatalogScope scope, Guid original, Guid alternate, string root) : IRecordingPlaybackSource
    {
        internal bool OriginalAvailable { get; set; } = true;

        /// <inheritdoc />
        public Task<Outcome<RecordingVersionDecision?>> ResolveOccurrenceAsync(QueueEntry occurrence, RecordingSelectionMode mode, Guid? explicitTrack,
            CancellationToken token)
        {
            var input = new RecordingVersionRequest(scope, occurrence, mode, true,
                new(scope, original, null, OriginalAvailable ? Path.Combine(root, "original.wav") : null, RecordingClassification.Studio, true),
                [new(scope, alternate, null, Path.Combine(root, "alternate.wav"), RecordingClassification.LivePerformance, true)], alternate, explicitTrack);
            return Task.FromResult<Outcome<RecordingVersionDecision?>>(new Outcome<RecordingVersionDecision?>.Success(RecordingVersionResolver.Resolve(input)));
        }
    }

    /// <summary>Records actual file handoffs without involving a hardware stream.</summary>
    private sealed class RecordingOutput : IPlaybackTransportTarget, IPlaybackFileTarget
    {
        private DeckState? current;
        internal List<(Guid Track, string? Path)> Preparations { get; } = [];

        /// <inheritdoc />
        public Task<Outcome<DeckState>> PrepareFileAsync(DeckId deck, Guid track, string path, TimeSpan position, TransportStatus status,
            CancellationToken token) => Set(deck, track, path, position, status);

        /// <inheritdoc />
        public Task<Outcome<DeckState>> ChangeAsync(DeckId deck, Guid trackId, TimeSpan? startPosition, TransportStatus status, CancellationToken token) =>
            startPosition is { } position ? Set(deck, trackId, null, position, status)
                : Task.FromResult<Outcome<DeckState>>(new Outcome<DeckState>.Success(current! with { Status = status }));

        /// <inheritdoc />
        public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid trackId, CancellationToken token) =>
            Task.FromResult<Outcome<DeckState>>(new Outcome<DeckState>.Success(current!));

        /// <inheritdoc />
        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken token) =>
            Task.FromResult<Outcome<DeckState>>(new Outcome<DeckState>.Success(current! with { Position = position }));

        /// <summary>Records exactly one transport handoff and its separate file path if supplied.</summary>
        private Task<Outcome<DeckState>> Set(DeckId deck, Guid track, string? path, TimeSpan position, TransportStatus status)
        {
            Preparations.Add((track, path));
            current = new(deck, track, position, TimeSpan.FromSeconds(20), status, true, 1);
            return Task.FromResult<Outcome<DeckState>>(new Outcome<DeckState>.Success(current));
        }
    }
}
