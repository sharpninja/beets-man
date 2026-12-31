using System.Collections.Immutable;
using Xunit;
using static BeetsMan.Testing.NativeAudioPolicyScenario;

namespace BeetsMan.Testing;

internal static class NativeAudioBehaviorScenario
{
    // Observation 12 at 12b6a8c9bf030e364d28acd155b5b2f04453d705, independently pinned before product implementation.
    internal static readonly AudioPresetReadback ApprovedPresets = new([31.25, 62.5, 125, 250, 500, 1000, 2000, 4000, 8000, 16000],
    [
        new("Flat", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0], 0),
        new("Classical", [0, 0, 0, 0, 0, 0, 0, -1.5, -3.5, -5], 0),
        new("Dance", [5, 5, 4, 2, 0.5, 0, -2, -3, -3.5, 0], 0),
        new("Pop", [-1, -0.5, 1.5, 3, 4, 3, 1, -0.5, -1, -1], 0),
        new("Reggae", [0, 0, 0, 0, -2, 0, 2, 3, 2, 0], 0),
        new("Rock", [4, 4, 3, -1, -3.5, -1.5, 0.5, 3, 5, 5.5], 0),
        new("Ska", [-1, -1, -2, -2, -0.5, 2, 2.5, 3.5, 4.5, 5], 0),
        new("Soft Rock", [2, 2, 2, 1.5, 0.5, -2, -2.5, -2.5, -1, 4.5], 0),
        new("Techno", [4, 4, 3, 1, -2, -2.5, -1, 1.5, 4.5, 4.5], 0)
    ]);

    internal static async Task GenreEqPrecedenceUsesOneProfile(INativeAudioPolicyScenario owner)
    {
        var presets = await owner.ReadPresetsAsync();
        Assert.True(ApprovedPresets.Frequencies.SequenceEqual(presets.Frequencies), "all ten Observation 12 band centers match");
        Assert.Equal(9, presets.Profiles.Length);
        foreach (var expected in ApprovedPresets.Profiles)
            VerifyProfile(expected, Assert.Single(presets.Profiles, profile => string.Equals(profile.Key, expected.Key, StringComparison.Ordinal)));

        var storedGenres = await owner.ReadStoredGenresAsync(Quiet);
        Assert.Equal([" Rock", "TeChNo "], storedGenres.Native.ToArray());
        Assert.Equal(["TECHNO ; Rock", "Unchanged embedded"], storedGenres.Embedded.ToArray());
        var sourceGenres = storedGenres.Native;
        await owner.SetGenreMapAsync("rock", "Rock");
        await owner.SetGenreMapAsync(" techno ", "Techno");
        await owner.SetGenreOrderAsync([" ROCK ", "techno"], true);
        Assert.True((await owner.ResolveProfileAsync(Quiet, sourceGenres)) == new AudioProfileReadback("Rock", AudioProfileSource.Genre),
            "one normalized genre priority selects one profile");
        await owner.SetGenreOrderAsync(["  techno", "ROCK", " TECHNO ", " Rock "], true);
        owner = await owner.ReopenAsync();
        Assert.True((await owner.ResolveProfileAsync(Quiet, sourceGenres)) == new AudioProfileReadback("Techno", AudioProfileSource.Genre),
            "reopen keeps the saved order of normalized genre priorities");
        Assert.True((await owner.ReadGenreOrderAsync()).SequenceEqual(["TECHNO", "ROCK"], StringComparer.Ordinal),
            "stored priorities deduplicate normalized genre keys and preserve first order after reopen");
        await VerifyStoredGenres(owner, storedGenres);
        await owner.SetGenreMapAsync(" TECHNO ", null);
        owner = await owner.ReopenAsync();
        Assert.Equal(new AudioProfileReadback("Rock", AudioProfileSource.Genre), await owner.ResolveProfileAsync(Quiet, sourceGenres));

        await owner.SaveProfileAsync(TrackProfile);
        await owner.SaveProfileAsync(AlbumProfile);
        await owner.AssignTrackAsync(Quiet, TrackProfile.Key);
        await owner.AssignAlbumAsync(Quiet, AlbumProfile.Key);
        owner = await owner.ReopenAsync();
        Assert.Equal(new AudioProfileReadback("Rock", AudioProfileSource.Genre), await owner.ResolveProfileAsync(OtherLibrary, sourceGenres));
        Assert.True((await owner.ResolveProfileAsync(Quiet, sourceGenres)) == new AudioProfileReadback(TrackProfile.Key, AudioProfileSource.Track),
            "track EQ wins over both assigned album EQ and active mapped genre EQ");
        Assert.True((await owner.ResolveProfileAsync(Loud, sourceGenres)) == new AudioProfileReadback(AlbumProfile.Key, AudioProfileSource.Album),
            "album EQ wins when no track EQ is assigned and mapped genre EQ is active");
        await owner.SetGenreOrderAsync(["rock"], false);
        owner = await owner.ReopenAsync();
        Assert.Equal(new AudioProfileReadback(TrackProfile.Key, AudioProfileSource.Track), await owner.ResolveProfileAsync(Quiet, sourceGenres));
        Assert.Equal(new AudioProfileReadback(AlbumProfile.Key, AudioProfileSource.Album), await owner.ResolveProfileAsync(Loud, sourceGenres));
        Assert.True((await owner.ResolveProfileAsync(OtherLibrary, sourceGenres)) == new AudioProfileReadback("Flat", AudioProfileSource.PlayerDefault),
            "disabling automatic genre EQ keeps explicit assignments and bypasses genre fallback");
        await owner.AssignTrackAsync(Quiet, null);
        await owner.AssignAlbumAsync(Quiet, null);
        Assert.Equal(new AudioProfileReadback("Flat", AudioProfileSource.PlayerDefault), await owner.ResolveProfileAsync(Quiet, sourceGenres));
        await VerifyStoredGenres(owner, storedGenres);
    }

    private static async Task VerifyStoredGenres(INativeAudioPolicyScenario owner, AudioGenreTags before)
    {
        var after = await owner.ReadStoredGenresAsync(Quiet);
        Assert.True(after.Native.SequenceEqual(before.Native), "genre settings preserve the independently reread native catalog tags");
        Assert.True(after.Embedded.SequenceEqual(before.Embedded), "genre settings preserve the independently reread embedded media tags");
    }

    /// <summary>Verifies the timing, inclusive saves, and disabling of automatic fades.</summary>
    /// <remarks>2026-12-29: Exercise disabled then enabled scheduling with the same stored offset and successor for FR-PLAYBACKPROFILE-001#ac-crossfade-offset.</remarks>
    /// <remarks>2026-12-30: Verify the full-duration offset still starts immediately with a shorter playable successor.</remarks>
    internal static async Task CrossfadeOffsetStartsAtExpectedPosition(INativeAudioPolicyScenario owner)
    {
        var duration = TimeSpan.FromSeconds(120);
        var entry = Guid.Parse("427db2ef-8ea5-454e-9065-d0bbd929867c");
        var clock = new AudioFadeClock(duration, TimeSpan.FromSeconds(112), true, true, entry, true);
        Assert.True(await owner.SaveFadeOffsetAsync(Quiet, duration, TimeSpan.FromSeconds(8)));
        owner = await owner.ReopenAsync();
        await VerifyFadeStarts(owner, clock, 112, entry);
        Assert.True((await owner.ReadFadeAsync(Quiet, clock with { Position = clock.Position - TimeSpan.FromTicks(1) })).StartedAt is null,
            "fade time is measured from the outgoing track end");
        await VerifyNoFade(owner, clock with { Automatic = false });
        await VerifyFadeStarts(owner, clock, 112, entry);
        await VerifyNoFade(owner, clock with { Playing = false });
        await VerifyNoFade(owner, clock with { Playable = false });
        await VerifyNoFade(owner, clock with { Successor = null });
        Assert.False(await owner.SaveFadeOffsetAsync(Quiet, duration, duration + TimeSpan.FromTicks(1)));
        Assert.False(await owner.SaveFadeOffsetAsync(Quiet, duration, TimeSpan.FromTicks(-1)));
        await VerifyFadeStarts(owner, clock, 112, entry);
        Assert.True(await owner.SaveFadeOffsetAsync(Quiet, duration, TimeSpan.Zero),
            "saving the inclusive zero offset succeeds");
        await VerifyNoFade(owner, clock with { Position = duration - TimeSpan.FromTicks(1) });
        await VerifyFadeStarts(owner, clock with { Position = duration }, 120, entry);
        Assert.True(await owner.SaveFadeOffsetAsync(Quiet, duration, duration),
            "saving the inclusive full-duration offset succeeds");
        await VerifyFadeStarts(owner, clock with { Position = TimeSpan.Zero }, 0, entry);
        owner = await owner.ReopenAsync();
        await VerifyFadeStarts(owner, clock with { Position = TimeSpan.Zero, SuccessorDuration = TimeSpan.FromSeconds(12) }, 0, entry);
        Assert.True(await owner.SaveFadeOffsetAsync(Quiet, duration, null));
        owner = await owner.ReopenAsync();
        await VerifyNoFade(owner, clock);
        await VerifyFadeStarts(owner, clock with { Position = TimeSpan.FromSeconds(116) }, 116, entry);
    }

    /// <summary>Retains distinct outgoing-track offsets for two tracks in the same album.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001 cover per-track persistence and selective clearing.</remarks>
    internal static async Task CrossfadeOffsetsStayWithOutgoingTrack(INativeAudioPolicyScenario owner)
    {
        var duration = TimeSpan.FromSeconds(120);
        var firstSuccessor = Guid.Parse("7af2ea2a-8e3a-49db-86f4-e117c7847f29");
        var secondSuccessor = Guid.Parse("45836b3b-9967-4dbe-93e6-2e739704b865");
        var first = new AudioFadeClock(duration, TimeSpan.FromSeconds(112), true, true, firstSuccessor, true);
        var second = first with { Position = TimeSpan.FromSeconds(110), Successor = secondSuccessor };

        Assert.True(await owner.SaveFadeOffsetAsync(Quiet, duration, TimeSpan.FromSeconds(8)));
        Assert.True(await owner.ReadFadeAsync(Loud, first) == new AudioFadeReadback(null, null),
            "the unsaved track must not inherit another track offset from the same album");
        Assert.True(await owner.SaveFadeOffsetAsync(Loud, duration, TimeSpan.FromSeconds(10)));
        owner = await owner.ReopenAsync();
        Assert.Equal(new AudioFadeReadback(TimeSpan.FromSeconds(112), firstSuccessor), await owner.ReadFadeAsync(Quiet, first));
        Assert.Equal(new AudioFadeReadback(TimeSpan.FromSeconds(110), secondSuccessor), await owner.ReadFadeAsync(Loud, second));

        Assert.True(await owner.SaveFadeOffsetAsync(Quiet, duration, null));
        owner = await owner.ReopenAsync();
        Assert.Equal(new AudioFadeReadback(null, null), await owner.ReadFadeAsync(Quiet, first));
        Assert.Equal(new AudioFadeReadback(TimeSpan.FromSeconds(116), firstSuccessor),
            await owner.ReadFadeAsync(Quiet, first with { Position = TimeSpan.FromSeconds(116) }));
        Assert.True(await owner.ReadFadeAsync(Loud, second) == new AudioFadeReadback(TimeSpan.FromSeconds(110), secondSuccessor),
            "clearing one outgoing track preserves the other track offset and exact successor");
    }

    internal sealed record ProcessingExpectation(bool Equalizer, AudioGainPolicy Leveling);

    internal static async Task OutputProcessingPreservesAppProcessing(INativeAudioPolicyScenario owner, bool equalizer, bool leveling)
    {
        await owner.SetAppEqualizerAsync(equalizer);
        var policy = await owner.SaveGainPolicyAsync(leveling, -18);
        await owner.MeasureAsync(Quiet, -24);
        await owner.SaveProfileAsync(TrackProfile);
        await owner.AssignTrackAsync(Quiet, TrackProfile.Key);
        await OutputProcessingReportsVerifiedCapability(owner, new(equalizer, policy));
    }

    internal static async Task OutputProcessingReportsVerifiedCapability(INativeAudioPolicyScenario owner, ProcessingExpectation? app = null)
    {
        var studio = new AudioEndpoint("fixture-native", "Studio DAC", Guid.Parse("75ecd45b-8055-4c5c-a5f4-9feaa2a553ce"));
        var desktop = studio with { Device = "Built-in output", Stream = Guid.Parse("e32d6855-dc6f-4e77-acdd-def3075f318a") };
        var movedStream = studio with { Stream = desktop.Stream };
        await owner.SelectOutputAsync(studio, true);
        await VerifyDevice(owner, studio, false, OutputProcessingState.Disabled, app);
        await owner.RequestBypassAsync(true);
        await VerifyDevice(owner, studio, true, OutputProcessingState.Requested, app);
        await owner.ConfirmBypassAsync(studio);
        await VerifyDevice(owner, studio, true, OutputProcessingState.Active, app);

        owner = await owner.ReopenAsync();
        await VerifyDevice(owner, studio, true, OutputProcessingState.Requested, app);
        await owner.ConfirmBypassAsync(studio);
        await VerifyDevice(owner, studio, true, OutputProcessingState.Active, app);
        await owner.SelectOutputAsync(desktop, false);
        await owner.ConfirmBypassAsync(studio);
        await VerifyDevice(owner, desktop, true, OutputProcessingState.Unavailable, app);
        await owner.SelectOutputAsync(movedStream, true);
        await owner.ConfirmBypassAsync(studio);
        await VerifyDevice(owner, movedStream, true, OutputProcessingState.Requested, app);
        await owner.ConfirmBypassAsync(movedStream);
        await VerifyDevice(owner, movedStream, true, OutputProcessingState.Active, app);
        await VerifyBackendOnlyChangeAndFailure(owner, movedStream, app);
        await owner.RequestBypassAsync(false);
        owner = await owner.ReopenAsync();
        await VerifyDevice(owner, movedStream with { Backend = "fixture-alternate-backend" }, false, OutputProcessingState.Disabled, app);
    }

    private static async Task VerifyBackendOnlyChangeAndFailure(INativeAudioPolicyScenario owner, AudioEndpoint original, ProcessingExpectation? app)
    {
        await owner.ConfirmBypassAsync(original, verified: false);
        await VerifyFailedConfirmation(owner, original, app);
        await owner.ConfirmBypassAsync(original);
        await VerifyDevice(owner, original, true, OutputProcessingState.Active, app);

        var replacedBackend = original with { Backend = "fixture-alternate-backend" };
        await owner.SelectOutputAsync(replacedBackend, supportsBypass: true);
        await VerifyDevice(owner, replacedBackend, true, OutputProcessingState.Requested, app,
            "switching only the backend invalidates its previous verification");
        await owner.ConfirmBypassAsync(original);
        await VerifyDevice(owner, replacedBackend, true, OutputProcessingState.Requested, app,
            "an earlier backend cannot verify bypass for the same endpoint and stream");
        await owner.ConfirmBypassAsync(replacedBackend);
        await VerifyDevice(owner, replacedBackend, true, OutputProcessingState.Active, app);
    }

    private static async Task VerifyFailedConfirmation(INativeAudioPolicyScenario owner, AudioEndpoint endpoint, ProcessingExpectation? app)
    {
        var observed = await owner.ReadProcessingAsync();
        Assert.True(observed.Endpoint == endpoint && observed.Requested && observed.Effective == OutputProcessingState.Requested &&
            observed.VerificationFailed, "explicit backend verification failure is observable and leaves requested bypass inactive");
        await VerifyAppProcessing(owner, observed, app);
    }

    private static async Task VerifyFadeStarts(INativeAudioPolicyScenario owner, AudioFadeClock clock, double seconds, Guid successor)
    {
        var observed = await owner.ReadFadeAsync(Quiet, clock);
        Assert.True(observed == new AudioFadeReadback(TimeSpan.FromSeconds(seconds), successor),
            "fade starts at the exact expected outgoing position and retains the successor occurrence");
    }

    private static async Task VerifyNoFade(INativeAudioPolicyScenario owner, AudioFadeClock clock) =>
        Assert.True((await owner.ReadFadeAsync(Quiet, clock)) == new AudioFadeReadback(null, null),
            "fade requires automatic mode, a playing track, the expected position and a playable successor");

    private static async Task VerifyDevice(INativeAudioPolicyScenario owner, AudioEndpoint endpoint, bool requested, OutputProcessingState expected,
        ProcessingExpectation? app, string message = "active bypass requires confirmation for the current app stream and endpoint")
    {
        var readback = await owner.ReadProcessingAsync();
        Assert.Equal((endpoint, requested), (readback.Endpoint, readback.Requested));
        Assert.True(readback.Effective == expected && !readback.VerificationFailed, message);
        await VerifyAppProcessing(owner, readback, app);
    }

    private static async Task VerifyAppProcessing(INativeAudioPolicyScenario owner, AudioProcessingReadback displayed, ProcessingExpectation? app)
    {
        var equalizer = await owner.ReadAppEqualizerAsync();
        Assert.True(equalizer == (app?.Equalizer ?? true) && displayed.AppEqualizerEnabled == equalizer,
            "system bypass preserves the independently read app EQ enable setting");
        if (app is null) return;
        var policy = await owner.ReadGainPolicyAsync();
        Assert.True(policy == app.Leveling && displayed.AppLevelingEnabled == policy.Enabled,
            "system bypass preserves the independently read leveling policy and target revision");
        var gain = await owner.ResolveGainAsync(Quiet);
        var expectedDb = app.Leveling.Enabled ? 6.0 : 0.0;
        Assert.True(gain == new AudioGainReadback(expectedDb, new(-24, 6, app.Leveling.TargetRevision)),
            "system bypass preserves stored and resolved per-track leveling");
        Assert.Equal(new AudioProfileReadback(TrackProfile.Key, AudioProfileSource.Track), await owner.ResolveProfileAsync(Quiet, []));
        var signal = new AudioSignal([0.10, -0.04], [0, 0]);
        var observer = new AudioCallbackObserver();
        var plan = await owner.ResolveRenderAsync(Quiet, Loud, signal, 0, 0.9, observer);
        Assert.True(plan.RequestedOutgoingDb == expectedDb && plan.AppliedOutgoingDb == expectedDb,
            "system bypass preserves leveling gain sent to the renderer");
        var eq = equalizer ? Math.Pow(10, 6.0 / 20) : 1;
        Assert.True(plan.EqAmplitude == eq, "system bypass preserves the independently resolved EQ sent to the renderer");
        var samples = observer.InCallback(() => owner.Render(plan, signal, observer));
        var multiplier = Math.Pow(10, expectedDb / 20) * eq;
        Assert.Equal(signal.Outgoing.Length, samples.Length);
        for (var index = 0; index < samples.Length; index++)
            Assert.Equal(signal.Outgoing[index] * multiplier, samples[index], 12);
        Assert.Equal(0, observer.CallsInsideCallback);
    }
}
