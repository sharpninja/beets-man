using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace BeetsMan.Testing;

internal enum AudioProfileSource { PlayerDefault, Genre, Album, Track }
internal enum AudioActivity { Profile, Repository, MediaFile, MetadataProvider, Logger, Dispatcher }
internal enum OutputProcessingState { Unavailable, Disabled, Requested, Active }

internal sealed record AudioTrack(Guid LibraryId, Guid TrackId, Guid AlbumId);
internal sealed record AudioProfile(string Key, ImmutableArray<double> Bands, double Preamp);
internal sealed record AudioPresetReadback(ImmutableArray<double> Frequencies, ImmutableArray<AudioProfile> Profiles);
internal sealed record AudioProfileReadback(string Key, AudioProfileSource Source);
internal sealed record AudioGainPolicy(bool Enabled, double TargetLufs, long TargetRevision);
internal sealed record AudioStoredGain(double IntegratedLufs, double GainOffsetDb, long GainTargetRevision);
internal sealed record AudioGainReadback(double EffectiveDb, AudioStoredGain? Stored);
internal sealed record AudioActivityReadback(AudioActivity Activity, bool DuringCallback);
internal sealed record AudioSignal(ImmutableArray<double> Outgoing, ImmutableArray<double> Incoming);
internal sealed record AudioRenderPlan(double RequestedOutgoingDb, double RequestedIncomingDb, double AppliedOutgoingDb,
    double AppliedIncomingDb, double EqAmplitude, double FadeOutgoing, double FadeIncoming, double Ceiling, bool Limited);
/// <summary>Describes the current outgoing position and the queued successor available to the fade.</summary>
/// <remarks>2026-12-30: Supply the shorter successor duration for FR-PLAYBACKPROFILE-001#ac-crossfade-offset.</remarks>
internal sealed record AudioFadeClock(TimeSpan Duration, TimeSpan Position, bool Automatic, bool Playing, Guid? Successor,
    bool Playable, TimeSpan? SuccessorDuration = null);
internal sealed record AudioFadeReadback(TimeSpan? StartedAt, Guid? StartedEntry);
internal sealed record AudioEndpoint(string Backend, string Device, Guid Stream);
internal sealed record AudioProcessingReadback(AudioEndpoint Endpoint, bool Requested, OutputProcessingState Effective, bool AppEqualizerEnabled,
    bool VerificationFailed = false, bool AppLevelingEnabled = false);
internal sealed record AudioGenreTags(ImmutableArray<string> Native, ImmutableArray<string> Embedded);

/// <summary>Exposes the persistence and media observations needed by the shared named EQ assignment fixture.</summary>
/// <remarks>2026-12-30: Bind TEST-PLAYBACKPROFILE-001#ac-eq-shared-assignment-production-reopen to the real desktop owner.</remarks>
internal interface ISharedEqAssignmentScenario
{
    Task<ISharedEqAssignmentScenario> ReopenEqAsync();
    Task<ImmutableDictionary<string, string>> ReadMediaDigestsAsync();
    Task SaveProfileAsync(AudioProfile profile);
    Task AssignTrackAsync(AudioTrack track, string? profile);
    Task AssignAlbumAsync(AudioTrack track, string? profile);
    Task<AudioProfile?> ReadProfileAsync(string profile);
    Task<AudioProfileReadback> ResolveProfileAsync(AudioTrack track, ImmutableArray<string> genres);
}

/// <summary>Exposes the same observations for a test-owned playback fixture and the later native owners.</summary>
/// <remarks>2026-12-12: Task 5 FR-PLAYBACKPROFILE-001 audio criteria and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
internal interface INativeAudioPolicyScenario : ISharedEqAssignmentScenario
{
    Task<AudioGainPolicy> SaveGainPolicyAsync(bool enabled, double target);
    Task<AudioGainPolicy> ReadGainPolicyAsync();
    Task MeasureAsync(AudioTrack track, double integratedLufs);
    Task<AudioGainReadback> ResolveGainAsync(AudioTrack track);
    Task<INativeAudioPolicyScenario> ReopenAsync();
    async Task<ISharedEqAssignmentScenario> ISharedEqAssignmentScenario.ReopenEqAsync() =>
        await ReopenAsync().ConfigureAwait(false);
    Task<AudioPresetReadback> ReadPresetsAsync();
    Task SetGenreMapAsync(string genre, string? profile);
    Task SetGenreOrderAsync(ImmutableArray<string> genres, bool automatic);
    Task<ImmutableArray<string>> ReadGenreOrderAsync();
    Task<AudioGenreTags> ReadStoredGenresAsync(AudioTrack track);
    Task SetAppEqualizerAsync(bool enabled);
    Task<bool> ReadAppEqualizerAsync();
    Task<AudioRenderPlan> ResolveRenderAsync(AudioTrack outgoing, AudioTrack incoming, AudioSignal signal, double fade, double ceiling, AudioCallbackObserver observe);
    ImmutableArray<double> Render(AudioRenderPlan plan, AudioSignal signal, AudioCallbackObserver observe);
    Task<bool> SaveFadeOffsetAsync(AudioTrack track, TimeSpan duration, TimeSpan? offset);
    Task<AudioFadeReadback> ReadFadeAsync(AudioTrack track, AudioFadeClock clock);
    Task SelectOutputAsync(AudioEndpoint endpoint, bool supportsBypass);
    Task RequestBypassAsync(bool enabled);
    Task ConfirmBypassAsync(AudioEndpoint endpoint, bool verified = true);
    Task<AudioProcessingReadback> ReadProcessingAsync();
}

/// <summary>Captures callback-originated activity independently from concurrently running control work.</summary>
internal sealed class AudioCallbackObserver
{
    private readonly ConcurrentQueue<AudioActivityReadback> calls = new();
    private readonly AsyncLocal<int> depth = new();

    internal ImmutableArray<AudioActivityReadback> Calls => [.. calls];
    internal int CallsInsideCallback => calls.Count(call => call.DuringCallback);
    internal void Record(AudioActivity activity) => calls.Enqueue(new(activity, depth.Value != 0));

    internal T InCallback<T>(Func<T> operation)
    {
        var previous = depth.Value;
        depth.Value = previous + 1;
        try { return operation(); }
        finally { depth.Value = previous; }
    }
}

internal static class NativeAudioPolicyScenario
{
    internal static readonly AudioTrack Quiet = new(Guid.Parse("25158f78-29be-4e3e-847e-b56bda75cc00"),
        Guid.Parse("faa00505-b141-45b2-8aca-795c3f4854a9"), Guid.Parse("c237f3e9-1826-4c14-8f72-80834cc3affc"));
    internal static readonly AudioTrack Loud = Quiet with { TrackId = Guid.Parse("b3d9ad92-8d70-4afe-aa63-b83aa576cb7f") };
    internal static readonly AudioTrack OtherLibrary = Quiet with { LibraryId = Guid.Parse("db76131c-71d9-4d42-becf-e153f90239e9") };
    internal static readonly AudioProfile TrackProfile = new("studio-track", [0, 0, 0, 0, 0, 6, 0, 0, 0, 0], 0);
    internal static readonly AudioProfile AlbumProfile = new("album-warm", [0, 0, 0, 2, 1, 0, 0, 0, 0, 0], 0);
    internal static readonly AudioSignal Overlap = new([0.70, -0.35, 0.14], [0.80, -0.16, -0.32]);
    private static readonly AudioSignal HealthyOverlap = new([0.10, 0.04, -0.03], [0.09, -0.06, 0.03]);

    internal static async Task PlaybackProfilesPersistAndAvoidClipping(INativeAudioPolicyScenario owner)
    {
        var baseline = await owner.ReadMediaDigestsAsync();
        Assert.Equal(2, baseline.Count);
        Assert.False((await owner.ReadGainPolicyAsync()).Enabled);
        var initial = await owner.SaveGainPolicyAsync(true, -18);
        await owner.MeasureAsync(Quiet, -24);
        await owner.MeasureAsync(Loud, -12);
        await owner.SaveProfileAsync(TrackProfile);
        await owner.SaveProfileAsync(AlbumProfile);
        await owner.AssignTrackAsync(Quiet, TrackProfile.Key);
        await owner.AssignAlbumAsync(Quiet, AlbumProfile.Key);
        await owner.SetGenreMapAsync("rock", "Rock");
        await owner.SetGenreOrderAsync(["rock"], automatic: true);
        owner = await owner.ReopenAsync();
        Assert.Equal(initial, await owner.ReadGainPolicyAsync());
        await VerifyPersistedAssignments(owner);
        await VerifyGain(owner, Quiet, -24, 6, initial.TargetRevision);
        await VerifyGain(owner, Loud, -12, -6, initial.TargetRevision);
        Assert.Equal(new AudioGainReadback(0, null), await owner.ResolveGainAsync(OtherLibrary));

        var changed = await owner.SaveGainPolicyAsync(true, -16);
        Assert.True(changed.TargetLufs == -16 && changed.TargetRevision == initial.TargetRevision + 1,
            "changing target advances its persisted revision");
        await VerifyGain(owner, Quiet, -24, 8, changed.TargetRevision);
        await VerifyGain(owner, Loud, -12, -4, changed.TargetRevision);
        owner = await owner.ReopenAsync();
        Assert.True((await owner.ReadGainPolicyAsync()) == changed, "reopen retains the changed target and revision");
        await VerifyGain(owner, Quiet, -24, 8, changed.TargetRevision);

        await owner.SaveGainPolicyAsync(false, -16);
        var bypass = await owner.ResolveGainAsync(Quiet);
        Assert.Equal(0, bypass.EffectiveDb);
        Assert.Equal(new AudioStoredGain(-24, 8, changed.TargetRevision), bypass.Stored);
        var reenabled = await owner.SaveGainPolicyAsync(true, -16);
        Assert.Equal(changed, reenabled);
        await VerifyGain(owner, Quiet, -24, 8, changed.TargetRevision);

        var observed = new AudioCallbackObserver();
        var render = await owner.ResolveRenderAsync(Quiet, Loud, Overlap, 0.5, 0.90, observed);
        VerifyHeadroom(render);
        VerifyCallback(owner, render, Overlap, observed, [0.900000000000, -0.389778354130, 0.059556708260]);
        await VerifyMixedSignalBelowCeiling(owner);
        var after = await owner.ReadMediaDigestsAsync();
        Assert.True(baseline.Count == after.Count && baseline.All(pair => after.GetValueOrDefault(pair.Key) == pair.Value),
            "playback preserves exact original and generated media bytes");
        await owner.AssignTrackAsync(Quiet, null);
        Assert.Equal(new AudioProfileReadback(AlbumProfile.Key, AudioProfileSource.Album), await owner.ResolveProfileAsync(Quiet, [" Rock "]));
    }

    /// <summary>Reuses one named EQ profile for two track assignments and clears them independently.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-eq-profiles and TEST-PLAYBACKPROFILE-001 verify reuse, restart, album inheritance and unchanged media.</remarks>
    internal static async Task SavedEqProfileSupportsIndependentTrackAssignments(ISharedEqAssignmentScenario owner)
    {
        var originalMedia = await owner.ReadMediaDigestsAsync();
        VerifyEqMediaReadback(originalMedia);
        await owner.SaveProfileAsync(TrackProfile);
        await owner.SaveProfileAsync(AlbumProfile);
        await owner.AssignAlbumAsync(Quiet, AlbumProfile.Key);
        await owner.AssignTrackAsync(Quiet, TrackProfile.Key);
        await owner.AssignTrackAsync(Loud, TrackProfile.Key);

        owner = await owner.ReopenEqAsync();
        var trackProfile = new AudioProfileReadback(TrackProfile.Key, AudioProfileSource.Track);
        Assert.True(await owner.ResolveProfileAsync(Quiet, []) == trackProfile,
            "reusing one saved EQ on a second track preserves the first track assignment");
        Assert.Equal(trackProfile, await owner.ResolveProfileAsync(Loud, []));
        VerifyProfile(TrackProfile, Assert.IsType<AudioProfile>(await owner.ReadProfileAsync(TrackProfile.Key)));

        await owner.AssignTrackAsync(Quiet, null);
        owner = await owner.ReopenEqAsync();
        Assert.Equal(new AudioProfileReadback(AlbumProfile.Key, AudioProfileSource.Album), await owner.ResolveProfileAsync(Quiet, []));
        Assert.True(await owner.ResolveProfileAsync(Loud, []) == trackProfile,
            "clearing one EQ assignment preserves the other track using the same saved profile");
        VerifyProfile(TrackProfile, Assert.IsType<AudioProfile>(await owner.ReadProfileAsync(TrackProfile.Key)));
        VerifyProfile(AlbumProfile, Assert.IsType<AudioProfile>(await owner.ReadProfileAsync(AlbumProfile.Key)));
        var currentMedia = await owner.ReadMediaDigestsAsync();
        Assert.True(originalMedia.Count == currentMedia.Count && originalMedia.All(item => currentMedia.GetValueOrDefault(item.Key) == item.Value),
            "Named EQ preserves original and generated bytes.");
    }

    /// <summary>Compares the baseline reporter with the independently hashed source and generated fixture contents.</summary>
    /// <remarks>2026-12-26: FR-PLAYBACKPROFILE-001#ac-eq-profiles and TEST-PLAYBACKPROFILE-001 reject stable placeholder digests.</remarks>
    private static void VerifyEqMediaReadback(ImmutableDictionary<string, string> observed) =>
        Assert.True(observed.GetValueOrDefault("Original.flac") == "E501F049129A1259951C322840A1C3568D096475719E39F9471C2FC2AAA9BE60" &&
            observed.GetValueOrDefault("Generated.flac") == "B02A3F0252D9BED0A0DEF5AF87FF0C1C135A1BA9EE9FBAFEB6F24C2D1E38306D",
            "Observe source and generated media digests.");

    private static async Task VerifyPersistedAssignments(INativeAudioPolicyScenario owner)
    {
        VerifyProfile(TrackProfile, Assert.IsType<AudioProfile>(await owner.ReadProfileAsync(TrackProfile.Key)));
        VerifyProfile(AlbumProfile, Assert.IsType<AudioProfile>(await owner.ReadProfileAsync(AlbumProfile.Key)));
        ImmutableArray<string> matchedGenre = [" Rock "];
        Assert.Equal(new AudioProfileReadback("Rock", AudioProfileSource.Genre), await owner.ResolveProfileAsync(OtherLibrary, matchedGenre));
        Assert.True((await owner.ResolveProfileAsync(Quiet, matchedGenre)) == new AudioProfileReadback(TrackProfile.Key, AudioProfileSource.Track),
            "track EQ has precedence after reopen");
        Assert.True((await owner.ResolveProfileAsync(Loud, matchedGenre)) == new AudioProfileReadback(AlbumProfile.Key, AudioProfileSource.Album),
            "album EQ has precedence over an active mapped genre");
        Assert.Equal(new AudioProfileReadback("Flat", AudioProfileSource.PlayerDefault), await owner.ResolveProfileAsync(OtherLibrary, []));
    }

    private static async Task VerifyGain(INativeAudioPolicyScenario owner, AudioTrack track, double measured, double expected, long revision)
    {
        var seen = await owner.ResolveGainAsync(track);
        Assert.True(Math.Abs(expected - seen.EffectiveDb) <= 0.000001, "effective gain uses the current target and measured recording");
        Assert.True(seen.Stored == new AudioStoredGain(measured, expected, revision),
            "stored gain uses the current target revision and exact recording scope");
    }

    private static void VerifyHeadroom(AudioRenderPlan plan)
    {
        Assert.Equal((8d, -4d, 0.5, 0.5, 0.90), (plan.RequestedOutgoingDb, plan.RequestedIncomingDb, plan.FadeOutgoing, plan.FadeIncoming, plan.Ceiling));
        Assert.Equal(1.995262314969, plan.EqAmplitude, 9);
        Assert.True(plan.Limited, "applied headroom must account for the combined EQ, gain and overlapping fade");
        Assert.Equal(0.011427492995, plan.AppliedOutgoingDb, 8);
        Assert.Equal(-11.988572507005, plan.AppliedIncomingDb, 8);
    }

    private static async Task VerifyMixedSignalBelowCeiling(INativeAudioPolicyScenario owner)
    {
        var observed = new AudioCallbackObserver();
        var safe = await owner.ResolveRenderAsync(Quiet, Loud, HealthyOverlap, 0.25, 0.90, observed);
        Assert.True(!safe.Limited && safe.AppliedOutgoingDb == 8 && safe.AppliedIncomingDb == -4,
            "mixes below the ceiling retain the requested gain");
        Assert.Equal((0.75, 0.25), (safe.FadeOutgoing, safe.FadeIncoming));
        VerifyCallback(owner, safe, HealthyOverlap, observed, [0.404216246986, 0.131472288911, -0.103325186978]);
    }

    private static void VerifyCallback(INativeAudioPolicyScenario owner, AudioRenderPlan plan, AudioSignal signal,
        AudioCallbackObserver observed, ImmutableArray<double> expected)
    {
        var rendered = observed.InCallback(() => owner.Render(plan, signal, observed));
        VerifyCallbackActivity(observed);
        Assert.True(rendered.Length == 3 && rendered.Max(Math.Abs) <= 0.900000001, "the callback renders the bounded mixed peak");
        for (var i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], rendered[i], 8);
    }

    /// <summary>Checks the same callback boundary for both scripted and real rendering.</summary>
    /// <remarks>2026-12-27: Reuse the activity assertions for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    internal static void VerifyCallbackActivity(AudioCallbackObserver observed)
    {
        Assert.True(observed.CallsInsideCallback == 0, "the render callback must avoid profile, repository, file, provider, logger and dispatcher work");
        Assert.Contains(observed.Calls, call => !call.DuringCallback && call.Activity == AudioActivity.Repository);
        Assert.Contains(observed.Calls, call => !call.DuringCallback && call.Activity == AudioActivity.Profile);
    }

    internal static void VerifyProfile(AudioProfile expected, AudioProfile actual)
    {
        Assert.Equal((expected.Key, expected.Preamp), (actual.Key, actual.Preamp));
        Assert.True(expected.Bands.SequenceEqual(actual.Bands), "EQ profile retains all ten exact band gains");
    }

    internal static string MediaDigest(string bytes) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bytes)));
}
