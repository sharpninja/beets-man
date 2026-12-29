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
    public async Task PreparedNativeOffsetsDriveEachSameAlbumSuccessorAfterReopen()
    {
        var binding = await SeedAsync();
        await VerifyScheduleAsync(binding, first, firstSuccessor, offsetSeconds: 8, expectedStartSeconds: 112);
        await VerifyScheduleAsync(binding, second, secondSuccessor, offsetSeconds: 10, expectedStartSeconds: 110);

        using (var store = LiteDbDesktopPlaylistStore.Open(Database, allowCreate: false))
        {
            INativePlaybackPolicyStore options = store;
            var saved = Accepted(await options.ReadTrackAsync(library, first, Token));
            Accepted(await options.SaveTrackAsync(saved with { CrossfadeOffsetTicks = null }, Token));
        }

        await VerifyScheduleAsync(binding, first, firstSuccessor, offsetSeconds: null, expectedStartSeconds: 116);
        await VerifyScheduleAsync(binding, second, secondSuccessor, offsetSeconds: 10, expectedStartSeconds: 110);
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
        int expectedStartSeconds, bool checkDisabled = false)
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
        using var engine = SoundFlowDecks.CreateEngine();
        var format = AudioFormat.Dvd;
        using var mixer = new Mixer(engine, format);
        using var decks = new SoundFlowDecks(engine, mixer, format, static () => { });
        var transport = new SoundFlowPlaybackTransport(reader, decks);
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
            transport.ReadPreparedCrossfadeOffset(DeckId.A, outgoing));

        var boundary = TimeSpan.FromSeconds(expectedStartSeconds);
        if (checkDisabled)
            await SendAsync(new SetMix(session, new MixEdit.AutoFadeEnabled(false)));

        var before = boundary - TimeSpan.FromMilliseconds(1);
        Assert.Equal(before, Accepted(await transport.SeekAsync(DeckId.A, outgoing, before, Token)).Position);
        await AssertNoPreparationAsync();
        Assert.Equal(boundary, Accepted(await transport.SeekAsync(DeckId.A, outgoing, boundary, Token)).Position);
        if (checkDisabled)
        {
            await AssertNoPreparationAsync();
            Assert.Equal(TimeSpan.FromSeconds(8), transport.ReadPreparedCrossfadeOffset(DeckId.A, outgoing));
            await SendAsync(new SetMix(session, new MixEdit.AutoFadeEnabled(true)));
        }

        var fading = await SendAsync(new AdvancePlayback(session));
        Assert.True(fading.Output!.FadeActive);
        Assert.Equal(boundary, fading.Position);
        Assert.Equal(original.EntryId, fading.ActiveQueueEntryId);
        var incoming = Assert.Single(fading.Decks, deck => deck.DeckId == DeckId.B && deck.Status == TransportStatus.Playing);
        Assert.Equal(next.TrackId, incoming.TrackId);
        Assert.Equal(next.TrackId, Accepted(await transport.ReadAsync(DeckId.B, successor, Token)).TrackId);

        var nearEnd = TimeSpan.FromSeconds(MediaDurationSeconds) - TimeSpan.FromMilliseconds(1);
        Assert.Equal(nearEnd, Accepted(await transport.SeekAsync(DeckId.A, outgoing, nearEnd, Token)).Position);
        var samples = new float[format.SampleRate / 100 * format.Channels];
        var promoted = fading;
        for (var attempt = 0; attempt < 40 && promoted.Output!.FadeActive; attempt++)
        {
            mixer.Process(samples, format.Channels);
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
    private async Task<NativeLibraryBinding> SeedAsync()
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
        Accepted(await options.SaveTrackAsync(new(library, first, 0, CrossfadeOffsetTicks: TimeSpan.FromSeconds(8).Ticks), Token));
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
