using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using SoundFlow.Components;
using SoundFlow.Structs;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Drives saved crossfade offsets from native catalog playback through the SoundFlow decks and playback scheduler.</summary>
/// <remarks>2026-12-29: Bind per-track offset isolation and Auto Fade off to FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
public sealed class NativeSoundFlowCrossfadeTests : IDisposable
{
    private const int MediaDurationSeconds = 120;
    private static readonly TimeSpan DefaultFade = TimeSpan.FromSeconds(4);
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("beets-soundflow-crossfade-");
    private readonly Guid library = Guid.NewGuid();
    private readonly Guid album = Guid.NewGuid();
    private readonly Guid first = Guid.NewGuid();
    private readonly Guid second = Guid.NewGuid();
    private readonly Guid firstSuccessor = Guid.NewGuid();
    private readonly Guid secondSuccessor = Guid.NewGuid();
    private CancellationToken Token => TestContext.Current.CancellationToken;
    private string Database => Path.Combine(folder.FullName, "desktop.db");

    /// <summary>Verifies that clearing one recording's offset preserves its sibling's timing across a store reopen.</summary>
    /// <remarks>2026-12-29: Detect a dropped prepared offset and verify each exact queue occurrence for FR-PLAYBACKPROFILE-001#ac-crossfade-offset.</remarks>
    [Fact]
    public Task PreparedNativeOffsetsDriveEachSameAlbumSuccessorAfterReopen() =>
        VerifySavedOffsetsAsync(useDesktopOutput: false);

    /// <summary>Exercises persisted timing through the same output adapter the desktop gives the scheduler.</summary>
    /// <remarks>2026-12-30: Detect a dropped prepared-offset read at the desktop boundary for FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public Task PreparedNativeOffsetsDriveEachSameAlbumSuccessorThroughDesktopOutput() =>
        VerifySavedOffsetsAsync(useDesktopOutput: true);

    /// <summary>Verifies that a never-configured track uses the default even when its sibling already has an offset.</summary>
    /// <remarks>2026-12-30: Bind the unsaved-sibling case through desktop output for FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task UnsavedSameAlbumSiblingUsesDefaultThroughDesktopOutput()
    {
        var binding = await SeedAsync(saveSecondOffset: false);
        await VerifyScheduleAsync(binding, second, secondSuccessor, offsetSeconds: null, expectedStartSeconds: 116,
            useDesktopOutput: true, earlierBoundarySeconds: 112);
    }

    /// <summary>Observes the actual incoming device stop before giving the scheduler its next poll.</summary>
    /// <remarks>2026-12-30: Prove the desktop transport's natural EOF and the final exact occurrence for FR-PLAYBACKPROFILE-001#ac-crossfade-offset.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task SavedFinalShortSuccessorSurvivesNativeEofBetweenPolls()
    {
        var binding = await SeedAsync(firstOffset: MediaDurationSeconds);
        await VerifyScheduleAsync(binding, first, firstSuccessor, offsetSeconds: MediaDurationSeconds, expectedStartSeconds: 0,
            useDesktopOutput: true, waitForIncomingEnd: true);
    }

    /// <summary>Checks both saved timings and the exact successors after selectively clearing one recording.</summary>
    private async Task VerifySavedOffsetsAsync(bool useDesktopOutput)
    {
        var binding = await SeedAsync();
        await VerifyScheduleAsync(binding, first, firstSuccessor, offsetSeconds: 8, expectedStartSeconds: 112,
            useDesktopOutput: useDesktopOutput);
        await VerifyScheduleAsync(binding, second, secondSuccessor, offsetSeconds: 10, expectedStartSeconds: 110,
            useDesktopOutput: useDesktopOutput);

        using (var store = LiteDbDesktopPlaylistStore.Open(Database, allowCreate: false))
        {
            INativePlaybackPolicyStore options = store;
            var saved = Accepted(await options.ReadTrackAsync(library, first, Token));
            Accepted(await options.SaveTrackAsync(saved with { CrossfadeOffsetTicks = null }, Token));
        }

        await VerifyScheduleAsync(binding, first, firstSuccessor, offsetSeconds: null, expectedStartSeconds: 116,
            useDesktopOutput: useDesktopOutput);
        await VerifyScheduleAsync(binding, second, secondSuccessor, offsetSeconds: 10, expectedStartSeconds: 110,
            useDesktopOutput: useDesktopOutput);
    }

    /// <summary>Observes the same prepared nonzero offset and successor without and with Auto Fade enabled.</summary>
    /// <remarks>2026-12-29: Bind the disabled and re-enabled timing control for FR-PLAYER-001#ac-fade and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task AutoFadeOffDoesNotPrepareTheQueuedSuccessorWithASavedOffset()
    {
        var binding = await SeedAsync();
        await VerifyScheduleAsync(binding, first, firstSuccessor, offsetSeconds: 8, expectedStartSeconds: 112, checkDisabled: true);
    }

    /// <summary>Runs the real native transport at a sample-aligned position on either side of the transition boundary.</summary>
    /// <remarks>2026-12-29: Read the prepared deck policy and observe the dispatcher start without a substitute playback clock.</remarks>
    private async Task VerifyScheduleAsync(NativeLibraryBinding binding, Guid outgoing, Guid successor, int? offsetSeconds,
        int expectedStartSeconds, bool checkDisabled = false, bool useDesktopOutput = false, int? earlierBoundarySeconds = null,
        bool waitForIncomingEnd = false)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(Database, allowCreate: false);
        var reader = new LiteDbCatalogReader(store, library, folder.FullName, () => false);
        reader.ActivateNativeCatalog(new(binding, new LocalCatalogMedia(folder.FullName), [],
            new Dictionary<Guid, BsonDocument> { [album] = new() { ["_id"] = album, ["Title"] = "Same album" } },
            new[] { first, second, firstSuccessor, secondSuccessor }.ToDictionary(track => track, track => new BsonDocument
            {
                ["_id"] = track,
                ["Title"] = track.ToString("N"),
                ["AlbumId"] = album,
                ["RelativePath"] = $"{track:N}.wav"
            }), new Dictionary<Guid, NativeTrackRatingTarget>(), []));
        using var desktopOutput = useDesktopOutput ? new SoundFlowPlaybackOutput(reader) : null;
        using var engine = useDesktopOutput ? null : SoundFlowDecks.CreateEngine();
        var format = AudioFormat.Dvd;
        using var mixer = engine is null ? null : new Mixer(engine, format);
        using var decks = engine is null ? null : new SoundFlowDecks(engine, mixer!, format, static () => { });
        IPlaybackTransportTarget transport = desktopOutput is not null ? desktopOutput : new SoundFlowPlaybackTransport(reader, decks!);
        var occurrences = Assert.IsAssignableFrom<IPlaybackOccurrenceTarget>(transport);
        var session = Guid.NewGuid();
        var request = new RequestContext(Guid.NewGuid(), null);
        var original = new QueueEntry(Guid.NewGuid(), outgoing, album);
        var next = new QueueEntry(Guid.NewGuid(), successor, album);
        var initial = new PlaybackState(session, 0, new(0, [original, next], false),
            PlaybackCapabilities.Transport | PlaybackCapabilities.Seek | PlaybackCapabilities.Mixer, TransportStatus.Stopped);
        var preferences = new PlaybackPreferenceHandlers(library, store);
        var dispatcher = preferences.Register(new PlaybackSessionHandlers(initial, DeckId.A, transport, store,
            fadePreference: preferences).Register(new())).Build();

        await SendAsync(new SetMix(session, new MixEdit.AutoFadeEnabled(true)));
        var started = await SendAsync(new PlayQueueEntry(session, original.EntryId));
        Assert.Equal(original.EntryId, started.ActiveQueueEntryId);
        Assert.Equal(TimeSpan.FromSeconds(MediaDurationSeconds), started.Duration);
        Assert.Equal(offsetSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null,
            occurrences.ReadPreparedCrossfadeOffset(DeckId.A, outgoing));

        var boundary = TimeSpan.FromSeconds(expectedStartSeconds);
        if (checkDisabled)
            await SendAsync(new SetMix(session, new MixEdit.AutoFadeEnabled(false)));

        if (earlierBoundarySeconds is { } earlierSeconds)
        {
            var earlier = TimeSpan.FromSeconds(earlierSeconds);
            Assert.Equal(earlier, Accepted(await transport.SeekAsync(DeckId.A, outgoing, earlier, Token)).Position);
            await AssertNoPreparationAsync();
        }

        if (boundary > TimeSpan.Zero)
        {
            var before = boundary - TimeSpan.FromMilliseconds(useDesktopOutput ? 500 : 1);
            Assert.Equal(before, Accepted(await transport.SeekAsync(DeckId.A, outgoing, before, Token)).Position);
            await AssertNoPreparationAsync();
            Assert.Equal(boundary, Accepted(await transport.SeekAsync(DeckId.A, outgoing, boundary, Token)).Position);
        }
        if (checkDisabled)
        {
            await AssertNoPreparationAsync();
            Assert.Equal(TimeSpan.FromSeconds(8), occurrences.ReadPreparedCrossfadeOffset(DeckId.A, outgoing));
            await SendAsync(new SetMix(session, new MixEdit.AutoFadeEnabled(true)));
        }

        var fading = await SendAsync(new AdvancePlayback(session));
        Assert.True(fading.Output!.FadeActive);
        Assert.InRange(fading.Position, boundary, boundary + TimeSpan.FromMilliseconds(useDesktopOutput ? 250 : 0));
        Assert.Equal(original.EntryId, fading.ActiveQueueEntryId);
        var incoming = Assert.Single(fading.Decks, deck => deck.DeckId == DeckId.B && deck.Status == TransportStatus.Playing);
        Assert.Equal(next.TrackId, incoming.TrackId);
        Assert.Equal(next.TrackId, Accepted(await transport.ReadAsync(DeckId.B, successor, Token)).TrackId);

        if (waitForIncomingEnd)
        {
            Accepted(await transport.SeekAsync(DeckId.B, successor, TimeSpan.FromSeconds(11.8), Token));
            var observed = incoming;
            for (var attempt = 0; attempt < 100 && observed.Status == TransportStatus.Playing; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), Token);
                observed = Accepted(await transport.ReadAsync(DeckId.B, successor, Token));
            }

            Assert.Equal(TransportStatus.Stopped, observed.Status);
            Assert.Equal(TimeSpan.FromSeconds(12), observed.Position);
            var consumed = await SendAsync(new AdvancePlayback(session));
            Assert.Equal(next.EntryId, consumed.ActiveQueueEntryId);
            Assert.Equal(TransportStatus.Stopped, consumed.Status);
            Assert.Equal(TimeSpan.FromSeconds(12), consumed.Position);
            Assert.False(consumed.Output!.FadeActive);
            Assert.Null(consumed.Output.FadeErrorCode);
            Assert.Equal(next.EntryId, Accepted(await store.ReadCheckpointAsync(session, Token))!.ActiveEntryId);
            return;
        }

        var nearEnd = TimeSpan.FromSeconds(MediaDurationSeconds) - TimeSpan.FromMilliseconds(1);
        Assert.Equal(nearEnd, Accepted(await transport.SeekAsync(DeckId.A, outgoing, nearEnd, Token)).Position);
        var samples = new float[format.SampleRate / 100 * format.Channels];
        var promoted = fading;
        for (var attempt = 0; attempt < 40 && promoted.Output!.FadeActive; attempt++)
        {
            mixer?.Process(samples, format.Channels);
            promoted = await SendAsync(new AdvancePlayback(session));
            if (promoted.Output!.FadeActive)
                await Task.Delay(TimeSpan.FromMilliseconds(10), Token);
        }
        Assert.False(promoted.Output!.FadeActive);
        Assert.Equal(next.EntryId, promoted.ActiveQueueEntryId);
        Assert.Equal(next.TrackId, promoted.ActiveTrackId);

        async Task<PlaybackState> SendAsync(ICommand<PlaybackState> command) =>
            Accepted(await dispatcher.SendAsync(command, new(request, Guid.NewGuid()), Token));

        async Task AssertNoPreparationAsync()
        {
            var state = await SendAsync(new AdvancePlayback(session));
            Assert.False(state.Output!.FadeActive);
            Assert.Equal(original.EntryId, state.ActiveQueueEntryId);
            Assert.DoesNotContain(state.Decks, deck => deck.DeckId == DeckId.B && deck.Ready);
            Assert.IsType<Outcome<DeckState>.Conflict>(await transport.ReadAsync(DeckId.B, successor, Token));
        }
    }

    /// <summary>Creates the native binding and saves distinct recording offsets in the real options store.</summary>
    /// <remarks>2026-12-29: Use synthetic PCM files and two same-album source identities for the scoped offset test.</remarks>
    private async Task<NativeLibraryBinding> SeedAsync(bool saveSecondOffset = true, int firstOffset = 8)
    {
        SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(folder.FullName, $"{first:N}.wav"), frequency: 400, seconds: MediaDurationSeconds);
        SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(folder.FullName, $"{second:N}.wav"), frequency: 600, seconds: MediaDurationSeconds);
        SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(folder.FullName, $"{firstSuccessor:N}.wav"), frequency: 800, seconds: 12);
        SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(folder.FullName, $"{secondSuccessor:N}.wav"), frequency: 1000, seconds: 12);
        using var store = LiteDbDesktopPlaylistStore.Open(Database, allowCreate: true);
        INativeLibraryBindingStore bindings = store;
        var binding = Accepted(await bindings.SaveNativeLibraryBindingAsync(new(store.StoreId, library, Guid.NewGuid(),
            Path.Combine(folder.FullName, "beets.yaml"), Path.Combine(folder.FullName, "catalog.db"),
            folder.FullName, new string('A', 64), null, 0), 0, Token));
        INativePlaybackPolicyStore options = store;
        Accepted(await options.SaveTrackAsync(new(library, first, 0, CrossfadeOffsetTicks: TimeSpan.FromSeconds(firstOffset).Ticks), Token));
        if (saveSecondOffset)
            Accepted(await options.SaveTrackAsync(new(library, second, 0, CrossfadeOffsetTicks: TimeSpan.FromSeconds(10).Ticks), Token));
        var preferences = new PlaybackPreferenceHandlers(library, store).Register(new()).Build();
        Accepted(await preferences.SendAsync(new SetLocalOverride(PlaybackPreferences.AutomaticFadeDuration,
            new PreferenceValue.Duration(DefaultFade), 0), new(new RequestContext(Guid.NewGuid(), null), Guid.NewGuid()), Token));
        return binding;
    }

    /// <summary>Returns the successful command or store result.</summary>
    private static T Accepted<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    /// <inheritdoc />
    public void Dispose() => folder.Delete(recursive: true);
}
