using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.MediaSetup;
using BeetsMan.Testing;
using LiteDB;
using Microsoft.Extensions.Logging.Abstractions;
using SoundFlow.Components;
using SoundFlow.Structs;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Proves the production LiteDB owner reopens exact scoped playback options.</summary>
/// <remarks>2026-12-27: Bind the persisted scope and revision assertions for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind and TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
public sealed class NativePlaybackOptionPersistenceTests
{
    /// <summary>Reads an existing policy through the production mapper with missing, cleared, or invalid genre mappings.</summary>
    /// <remarks>2026-12-27: Bind the optional field contract for TEST-RECORDS-002#ac-task5-playback-mapper-parity and FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
    [Theory]
    [InlineData("missing", true)]
    [InlineData("empty", true)]
    [InlineData("null", false)]
    [InlineData("malformed", false)]
    public async Task SavedGenreMappingsRespectOptionalFieldCompatibility(string field, bool valid)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-policy-genre-compatibility-");
        try
        {
            var path = Path.Combine(folder.FullName, "desktop.db");
            using (LiteDbDesktopPlaylistStore.Open(path, allowCreate: true)) { }
            using (var database = new LiteDatabase(path))
                database.GetCollection<BsonDocument>("playback_policy").Upsert(PlaybackPolicyGenreCompatibility.CreateRow(field));

            using var owner = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
            INativePlaybackPolicyStore store = owner;
            var outcome = await store.ReadPolicyAsync(token);
            PlaybackPolicyGenreCompatibility.Verify(valid, outcome);
            if (valid)
            {
                var input = new NativePlaybackPolicyInput(Guid.NewGuid(), Guid.NewGuid(), null, ["rock"]);
                var resolved = Success(await new NativePlaybackPolicyResolver(store).ResolveAsync(input, token));
                Assert.Equal(PlaybackProfileSource.PlayerDefault, resolved.EqualizerSource);
                Assert.Null(resolved.Equalizer);
                var read = Success(outcome);
                var changed = Success(await store.SavePolicyAsync(read, read with { LoudnessEnabled = false }, token));
                Assert.Equal(read.TargetRevision, changed.TargetRevision);
                Assert.Equal(read.GenreRevision, changed.GenreRevision);
                Assert.Empty(changed.OrderedGenreMappings);
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Reopens named profiles, local target, genre priority, per-track measurement and independent album assignment.</summary>
    [Fact]
    public async Task ScopedOptionsReopenWithStableKeysAndRejectStaleDrafts()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-playback-options-");
        var path = Path.Combine(folder.FullName, "desktop.db");
        var library = Guid.Parse("25158f78-29be-4e3e-847e-b56bda75cc00");
        var quiet = Guid.Parse("faa00505-b141-45b2-8aca-795c3f4854a9");
        var loud = Guid.Parse("b3d9ad92-8d70-4afe-aa63-b83aa576cb7f");
        var album = Guid.Parse("c237f3e9-1826-4c14-8f72-80834cc3affc");
        var foreign = Guid.Parse("db76131c-71d9-4d42-becf-e153f90239e9");
        var profileId = Guid.NewGuid();
        var albumProfileId = Guid.NewGuid();
        try
        {
            long initialTargetRevision;
            using (var initial = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                INativePlaybackPolicyStore store = initial;
                var profile = new NativePlaybackProfile(profileId, 0, "studio-track",
                    [new(31.25, 0), new(62.5, 0), new(125, 0), new(250, 0), new(500, 0), new(1000, 6),
                        new(2000, 0), new(4000, 0), new(8000, 0), new(16000, 0)], 0, PlaybackProfileKind.Custom);
                Assert.Equal(1, Success(await store.SaveProfileAsync(profile, token)).Revision);
                Assert.Equal(1, Success(await store.SaveProfileAsync(profile with { ProfileId = albumProfileId, Name = "album-warm" }, token)).Revision);

                var original = Success(await store.ReadPolicyAsync(token));
                Assert.False(original.LoudnessEnabled);
                var enabled = Success(await store.SavePolicyAsync(original, original with
                {
                    LoudnessEnabled = true, TargetLufs = -18, GenreEqEnabled = true,
                    OrderedGenreMappings = [new(" rock ", profileId), new("Jazz", albumProfileId), new("ROCK", albumProfileId)]
                }, token));
                initialTargetRevision = enabled.TargetRevision;
                Assert.Equal(original.TargetRevision + 1, initialTargetRevision);
                Assert.True(enabled.OrderedGenreMappings.Select(x => x.Genre).SequenceEqual(["ROCK", "JAZZ"], StringComparer.Ordinal));
                Assert.Equal(profileId, enabled.OrderedGenreMappings[0].ProfileId);

                var quietOptions = new NativeTrackPlaybackOptions(library, quiet, 0, -24, 6, enabled.TargetRevision, TimeSpan.FromSeconds(8).Ticks, profileId);
                Assert.Equal(1, Success(await store.SaveTrackAsync(quietOptions, token)).Revision);
                Assert.Equal(1, Success(await store.SaveTrackAsync(new(library, loud, 0, -12, -6, enabled.TargetRevision), token)).Revision);
                Assert.Equal(1, Success(await store.SaveAlbumAsync(new(library, album, 0, albumProfileId), token)).Revision);
            }

            using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
            INativePlaybackPolicyStore persisted = reopened;
            var policy = Success(await persisted.ReadPolicyAsync(token));
            Assert.True(policy.LoudnessEnabled);
            Assert.Equal(-18, policy.TargetLufs);
            Assert.Equal(initialTargetRevision, policy.TargetRevision);
            Assert.True(policy.OrderedGenreMappings.Select(x => x.Genre).SequenceEqual(["ROCK", "JAZZ"], StringComparer.Ordinal));

            var saved = Success(await persisted.ReadTrackAsync(library, quiet, token));
            Assert.Equal(-24, saved.IntegratedLufs);
            Assert.Equal(6, saved.GainOffsetDb);
            Assert.Equal(initialTargetRevision, saved.GainTargetRevision);
            Assert.Equal(TimeSpan.FromSeconds(8).Ticks, saved.CrossfadeOffsetTicks);
            Assert.Equal(profileId, saved.EqProfileId);
            Assert.Equal(-6, Success(await persisted.ReadTrackAsync(library, loud, token)).GainOffsetDb);
            Assert.Null(Success(await persisted.ReadTrackAsync(foreign, quiet, token)).EqProfileId);
            Assert.Equal(albumProfileId, Success(await persisted.ReadAlbumAsync(library, album, token)).EqProfileId);
            Assert.Null(Success(await persisted.ReadAlbumAsync(foreign, album, token)).EqProfileId);
            Assert.Equal("studio-track", Success(await persisted.ReadProfileAsync(profileId, token))?.Name);

            var disabled = Success(await persisted.SavePolicyAsync(policy, policy with { LoudnessEnabled = false }, token));
            Assert.Equal(initialTargetRevision, disabled.TargetRevision);
            Assert.IsType<Outcome<NativePlaybackPolicy>.Conflict>(await persisted.SavePolicyAsync(policy, policy with { TargetLufs = -22 }, token));
            var retargeted = Success(await persisted.SavePolicyAsync(disabled, disabled with { TargetLufs = -22 }, token));
            Assert.Equal(initialTargetRevision + 1, retargeted.TargetRevision);
            Assert.Equal(disabled.OrderedGenreMappings, retargeted.OrderedGenreMappings.AsEnumerable());

            var cleared = Success(await persisted.SaveTrackAsync(saved with { EqProfileId = null, CrossfadeOffsetTicks = null }, token));
            Assert.Null(cleared.EqProfileId);
            Assert.Null(cleared.CrossfadeOffsetTicks);
            Assert.IsType<Outcome<NativeTrackPlaybackOptions>.Conflict>(await persisted.SaveTrackAsync(saved with { GainOffsetDb = 2 }, token));
            Assert.Equal(albumProfileId, Success(await persisted.ReadAlbumAsync(library, album, token)).EqProfileId);
            Assert.Equal(-6, Success(await persisted.ReadTrackAsync(library, loud, token)).GainOffsetDb);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Verifies explicit track, album and genre precedence at the control-to-mixer boundary.</summary>
    /// <remarks>2026-12-27: Bind FR-PLAYBACKPROFILE-001#ac-eq-profiles, ac-genre-eq and ac-loudness to the production resolver and database.</remarks>
    [Fact]
    public async Task ResolvesOnlyOneProfileAndRefreshesStaleGainBeforePreparingSound()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-playback-resolution-");
        try
        {
            using var database = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "desktop.db"), allowCreate: true);
            INativePlaybackPolicyStore store = database;
            var library = Guid.NewGuid();
            var track = Guid.NewGuid();
            var album = Guid.NewGuid();
            var flat = new NativePlaybackProfile(Guid.NewGuid(), 0, "genre", [new(31.25, 0), new(62.5, 0), new(125, 0),
                new(250, 0), new(500, 0), new(1000, 0), new(2000, 0), new(4000, 0), new(8000, 0), new(16000, 0)], 0, PlaybackProfileKind.Custom);
            var genre = Success(await store.SaveProfileAsync(flat, token));
            var assigned = Success(await store.SaveProfileAsync(flat with { ProfileId = Guid.NewGuid(), Name = "explicit" }, token));
            Success(await store.SaveAlbumAsync(new(library, album, 0, assigned.ProfileId), token));
            var baseline = Success(await store.ReadPolicyAsync(token));
            var policy = Success(await store.SavePolicyAsync(baseline, baseline with
            {
                LoudnessEnabled = true, TargetLufs = -18, GenreEqEnabled = true,
                OrderedGenreMappings = [new("Jazz", genre.ProfileId), new("Rock", assigned.ProfileId)]
            }, token));
            var currentTrack = Success(await store.SaveTrackAsync(new(library, track, 0, -24), token));
            var resolver = new NativePlaybackPolicyResolver(store);
            var input = new NativePlaybackPolicyInput(library, track, album, ["rock", "jazz"]);
            var albumResult = Success(await resolver.ResolveAsync(input, token));
            Assert.Equal(PlaybackProfileSource.Album, albumResult.EqualizerSource);
            Assert.Equal(assigned.ProfileId, albumResult.Equalizer?.ProfileId);
            Assert.Equal(6, albumResult.RequestedGainDb);
            var genreResult = Success(await resolver.ResolveAsync(input with { StableAlbumId = null }, token));
            Assert.Equal(PlaybackProfileSource.Genre, genreResult.EqualizerSource);
            Assert.Equal(genre.ProfileId, genreResult.Equalizer?.ProfileId);

            var refreshed = Success(await store.ReadTrackAsync(library, track, token));
            Assert.Equal(policy.TargetRevision, refreshed.GainTargetRevision);
            Assert.True(refreshed.Revision > currentTrack.Revision);
            Success(await store.SaveTrackAsync(refreshed with { EqProfileId = genre.ProfileId }, token));
            Success(await store.SavePolicyAsync(policy, policy with { LoudnessEnabled = false, GenreEqEnabled = false }, token));
            var explicitResult = Success(await resolver.ResolveAsync(input, token));
            Assert.Equal(PlaybackProfileSource.Track, explicitResult.EqualizerSource);
            Assert.Equal(genre.ProfileId, explicitResult.Equalizer?.ProfileId);
            Assert.Equal(0, explicitResult.RequestedGainDb);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Renders two real decoded tones through the same mixer used by native output.</summary>
    /// <remarks>2026-12-27: Verify prepared native gain, one EQ bank and overlap headroom for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task PreparedSoundFlowPolicyAppliesGainAndBoundsOverlap()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-playback-headroom-");
        try
        {
            var path = Path.Combine(folder.FullName, "tone.wav");
            SoundFlowSeekIntegrationTests.WriteWave(path, frequency: 1000);
            var before = await File.ReadAllBytesAsync(path, token);
            var flat = ResolvedNativePlaybackPolicy.Default;
            var boost = flat with { RequestedGainDb = 6 };
            var alone = await RenderAsync(path, flat, flat, false, token);
            var raised = await RenderAsync(path, boost, flat, false, token);
            var overlap = await RenderAsync(path, boost, boost, true, token);
            var equalizer = new NativePlaybackProfile(Guid.NewGuid(), 1, "Test tone", [new(31.25, 0), new(62.5, 0), new(125, 0),
                new(250, 0), new(500, 0), new(1000, 6), new(2000, 0), new(4000, 0), new(8000, 0), new(16000, 0)], 0, PlaybackProfileKind.Custom);
            var equalized = await RenderAsync(path, flat with { Equalizer = equalizer, EqualizerSource = PlaybackProfileSource.Track }, flat, false, token);
            Assert.True(alone > 0.02);
            Assert.InRange(raised / alone, 1.9, 2.1);
            Assert.InRange(overlap / raised, 0.95, 1.06);
            Assert.True(overlap <= 1);
            Assert.InRange(equalized / alone, 1.65, 2.24);
            Assert.Equal(before, await File.ReadAllBytesAsync(path, token));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Measures the distinct loudness and true peak of quiet and loud input bytes without modifying either file.</summary>
    /// <remarks>2026-12-27: Bind true peak and integrated LUFS to the validated FFmpeg runtime for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    [Fact]
    public async Task FfmpegMeasuresBothNativePlaybackInputsWithoutWritingMedia()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-playback-loudness-");
        try
        {
            var quiet = Path.Combine(folder.FullName, "quiet.wav");
            var loud = Path.Combine(folder.FullName, "loud.wav");
            SoundFlowSeekIntegrationTests.WriteWave(quiet, frequency: 1000, amplitude: 3000);
            SoundFlowSeekIntegrationTests.WriteWave(loud, frequency: 1000, amplitude: 12000);
            var quietBytes = await File.ReadAllBytesAsync(quiet, token);
            var loudBytes = await File.ReadAllBytesAsync(loud, token);
            var measurement = new FfmpegPlaybackLoudnessAnalyzer(new(new FfmpegProcessProbe()),
                DesktopStartup.EnumerateFfmpegCandidates().ToArray(), NullLogger.Instance);
            var first = Assert.IsType<PlaybackLoudnessMeasurement>(await measurement.MeasureAsync(quiet, token));
            var second = Assert.IsType<PlaybackLoudnessMeasurement>(await measurement.MeasureAsync(loud, token));
            Assert.InRange(second.IntegratedLufs - first.IntegratedLufs, 11.8, 12.2);
            Assert.InRange(first.TruePeakDb, -21, -20.5);
            Assert.InRange(second.TruePeakDb, -9, -8.5);
            Assert.Equal(second, await measurement.MeasureAsync(loud, token));
            Assert.Equal(quietBytes, await File.ReadAllBytesAsync(quiet, token));
            Assert.Equal(loudBytes, await File.ReadAllBytesAsync(loud, token));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Reads the real mixer selection as the dominant deck changes and the listener bypasses EQ.</summary>
    /// <remarks>2026-12-27: Keep the reported profile and source tied to the applied filter for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    [Fact]
    public async Task MixerReportsTheAppliedEqualizerFromTheDominantDeck()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-eq-readback-");
        try
        {
            var path = Path.Combine(folder.FullName, "tone.wav");
            SoundFlowSeekIntegrationTests.WriteWave(path, frequency: 1000);
            var first = new NativePlaybackProfile(Guid.NewGuid(), 1, "Track profile", [new(31.25, 0), new(62.5, 0),
                new(125, 0), new(250, 0), new(500, 0), new(1000, 2), new(2000, 0), new(4000, 0), new(8000, 0), new(16000, 0)],
                0, PlaybackProfileKind.Custom);
            var second = first with { ProfileId = Guid.NewGuid(), Name = "Album profile" };
            var fallback = ResolvedNativePlaybackPolicy.Default;
            using var engine = SoundFlowDecks.CreateEngine();
            var format = AudioFormat.Dvd;
            using var mixer = new Mixer(engine, format);
            using var decks = new SoundFlowDecks(engine, mixer, format, static () => { });
            Assert.Null(decks.ReadAppliedEqualizer());

            Success(await decks.PrepareAsync(DeckId.A, Guid.NewGuid(), path, TimeSpan.Zero, TransportStatus.Playing,
                fallback with { Equalizer = first, EqualizerSource = PlaybackProfileSource.Track }, token));
            Success(await decks.PrepareAsync(DeckId.B, Guid.NewGuid(), path, TimeSpan.Zero, TransportStatus.Playing,
                fallback with { Equalizer = second, EqualizerSource = PlaybackProfileSource.Album }, token));
            Assert.Equal(new AppliedPlaybackEqualizer(DeckId.A, first.ProfileId, first.Name, PlaybackProfileSource.Track, false),
                decks.ReadAppliedEqualizer());

            var blend = PlaybackMixSettings.Default with { CrossfaderPosition = 0.5 };
            Assert.True(Success(await decks.ApplyMixAsync(blend, false, token)));
            Assert.Equal(new AppliedPlaybackEqualizer(DeckId.B, second.ProfileId, second.Name, PlaybackProfileSource.Album, false),
                decks.ReadAppliedEqualizer());

            Assert.True(Success(await decks.ApplyMixAsync(blend with { EqualizerBypassed = true }, false, token)));
            Assert.Equal(new AppliedPlaybackEqualizer(DeckId.B, second.ProfileId, second.Name, PlaybackProfileSource.Album, true),
                decks.ReadAppliedEqualizer());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Reads the steady-state peak produced by the real SoundFlow mixer without opening an output device.</summary>
    private static async Task<float> RenderAsync(string path, ResolvedNativePlaybackPolicy first, ResolvedNativePlaybackPolicy second,
        bool overlap, CancellationToken token)
    {
        using var engine = SoundFlowDecks.CreateEngine();
        var format = AudioFormat.Dvd;
        using var mixer = new Mixer(engine, format);
        using var decks = new SoundFlowDecks(engine, mixer, format, static () => { },
            PlaybackMixSettings.Default with { CrossfaderPosition = 0.5 });
        Success(await decks.PrepareAsync(DeckId.A, Guid.NewGuid(), path, TimeSpan.Zero, TransportStatus.Playing, first, token));
        if (overlap)
            Success(await decks.PrepareAsync(DeckId.B, Guid.NewGuid(), path, TimeSpan.Zero, TransportStatus.Playing, second, token));
        var samples = new float[format.SampleRate * format.Channels / 10];
        mixer.Process(samples, format.Channels);
        return samples.Skip(samples.Length / 2).Max(sample => Math.Abs(sample));
    }

    /// <summary>Requires the real repository operation to produce a successful readback.</summary>
    private static T Success<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;
}
