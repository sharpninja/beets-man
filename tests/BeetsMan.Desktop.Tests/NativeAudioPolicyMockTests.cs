using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeAudioBehaviorScenario;

namespace BeetsMan.Testing;

/// <summary>Qualifies the Task 5 audio processing cases against an independent test-owned policy and render owner.</summary>
/// <remarks>2026-12-12: Task 5 TR-PLAYBACKPROFILE-ARCH-001#ac-contract and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
public sealed partial class NativeAudioPolicyMockTests
{
    /// <summary>Observes persisted target, offset and EQ state and independently checks the callback output and dependencies.</summary>
    /// <remarks>FR-PLAYBACKPROFILE-001#ac-loudness and FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    [Fact]
    public Task PlaybackProfilesPersistAndAvoidClipping() =>
        NativeAudioPolicyScenario.PlaybackProfilesPersistAndAvoidClipping(new NativeAudioPolicyMockOwner());

    /// <summary>Checks all nine approved genre EQ profiles and persisted single-match precedence.</summary>
    /// <remarks>FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
    [Fact]
    public Task GenreEqPrecedenceUsesOneProfile() =>
        NativeAudioBehaviorScenario.GenreEqPrecedenceUsesOneProfile(new NativeAudioPolicyMockOwner());

    /// <summary>Verifies the exact outgoing offset and timing conditions with a test-owned clock.</summary>
    /// <remarks>FR-PLAYBACKPROFILE-001#ac-crossfade-offset.</remarks>
    [Fact]
    public Task CrossfadeOffsetStartsAtExpectedPosition() =>
        NativeAudioBehaviorScenario.CrossfadeOffsetStartsAtExpectedPosition(new NativeAudioPolicyMockOwner());

    /// <summary>Distinguishes saved request from confirmed processing for the exact application stream.</summary>
    /// <remarks>FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    [Fact]
    public Task OutputProcessingReportsVerifiedCapability() =>
        NativeAudioBehaviorScenario.OutputProcessingReportsVerifiedCapability(new NativeAudioPolicyMockOwner());

    [Theory]
    [InlineData(nameof(NativeAudioDefect.StaleTargetRevision), "changing target advances its persisted revision")]
    [InlineData(nameof(NativeAudioDefect.StaleStoredGain), "effective gain uses the current target and measured recording")]
    [InlineData(nameof(NativeAudioDefect.TrackLosesToAlbum), "track EQ has precedence after reopen")]
    [InlineData(nameof(NativeAudioDefect.DropsSavedTrackAssignment), "track EQ has precedence after reopen")]
    [InlineData(nameof(NativeAudioDefect.GenreWinsOverTrack), "track EQ has precedence after reopen")]
    [InlineData(nameof(NativeAudioDefect.GenreWinsOverAlbum), "album EQ has precedence over an active mapped genre")]
    [InlineData(nameof(NativeAudioDefect.ResolvesProfileInCallback), "the render callback must avoid profile, repository, file, provider, logger and dispatcher work")]
    [InlineData(nameof(NativeAudioDefect.ReadsRepositoryInCallback), "the render callback must avoid profile, repository, file, provider, logger and dispatcher work")]
    [InlineData(nameof(NativeAudioDefect.ReadsFileInCallback), "the render callback must avoid profile, repository, file, provider, logger and dispatcher work")]
    [InlineData(nameof(NativeAudioDefect.LooksUpProviderInCallback), "the render callback must avoid profile, repository, file, provider, logger and dispatcher work")]
    [InlineData(nameof(NativeAudioDefect.LogsInCallback), "the render callback must avoid profile, repository, file, provider, logger and dispatcher work")]
    [InlineData(nameof(NativeAudioDefect.DispatchesInCallback), "the render callback must avoid profile, repository, file, provider, logger and dispatcher work")]
    [InlineData(nameof(NativeAudioDefect.IgnoresHeadroom), "applied headroom must account for the combined EQ, gain and overlapping fade")]
    [InlineData(nameof(NativeAudioDefect.LimitsSafeSignal), "mixes below the ceiling retain the requested gain")]
    [InlineData(nameof(NativeAudioDefect.RendersRequestedGain), "the callback renders the bounded mixed peak")]
    [InlineData(nameof(NativeAudioDefect.RewritesMedia), "playback preserves exact original and generated media bytes")]
    public async Task PlaybackProfileAssertionRejectsWrongBoundaries(string defect, string expected)
    {
        var owner = new NativeAudioPolicyMockOwner(Enum.Parse<NativeAudioDefect>(defect));
        await VerifyFault(() => NativeAudioPolicyScenario.PlaybackProfilesPersistAndAvoidClipping(owner), expected);
    }

    [Theory]
    [InlineData(nameof(NativeAudioDefect.WrongPresetCenter), "all ten Observation 12 band centers match")]
    [InlineData(nameof(NativeAudioDefect.WrongPresetBand), "EQ profile retains all ten exact band gains")]
    [InlineData(nameof(NativeAudioDefect.StacksGenreProfiles), "one normalized genre priority selects one profile")]
    [InlineData(nameof(NativeAudioDefect.LosesGenreOrder), "reopen keeps the saved order of normalized genre priorities")]
    [InlineData(nameof(NativeAudioDefect.KeepsDuplicateGenrePriorities), "stored priorities deduplicate normalized genre keys and preserve first order after reopen")]
    [InlineData(nameof(NativeAudioDefect.GenreWinsOverTrack), "track EQ wins over both assigned album EQ and active mapped genre EQ")]
    [InlineData(nameof(NativeAudioDefect.GenreWinsOverAlbum), "album EQ wins when no track EQ is assigned and mapped genre EQ is active")]
    [InlineData(nameof(NativeAudioDefect.IgnoresGenreOff), "disabling automatic genre EQ keeps explicit assignments and bypasses genre fallback")]
    [InlineData(nameof(NativeAudioDefect.RewritesNativeGenreTags), "genre settings preserve the independently reread native catalog tags")]
    [InlineData(nameof(NativeAudioDefect.RewritesEmbeddedGenreTags), "genre settings preserve the independently reread embedded media tags")]
    public async Task GenreEqAssertionRejectsWrongProfiles(string defect, string expected)
    {
        var owner = new NativeAudioPolicyMockOwner(Enum.Parse<NativeAudioDefect>(defect));
        await VerifyFault(() => NativeAudioBehaviorScenario.GenreEqPrecedenceUsesOneProfile(owner), expected);
    }

    /// <summary>Verifies nonexclusive named profile reuse and scoped removal after restart.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-eq-profiles and TEST-PLAYBACKPROFILE-001.</remarks>
    [Fact]
    public Task SavedEqProfileSupportsIndependentTrackAssignments() =>
        NativeAudioPolicyScenario.SavedEqProfileSupportsIndependentTrackAssignments(new NativeAudioPolicyMockOwner());

    /// <summary>Rejects losing an assignment when the profile is reused or cleared on another track.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-eq-profiles and TEST-PLAYBACKPROFILE-001.</remarks>
    [Theory]
    [InlineData(nameof(NativeAudioDefect.LimitsTrackProfileReuse), "reusing one saved EQ on a second track preserves the first track assignment")]
    [InlineData(nameof(NativeAudioDefect.ClearsEveryMatchingTrackAssignment), "clearing one EQ assignment preserves the other track")]
    public async Task SavedEqProfileRejectsWrongAssignmentScope(string defect, string expected)
    {
        var owner = new NativeAudioPolicyMockOwner(Enum.Parse<NativeAudioDefect>(defect));
        await VerifyFault(() => NativeAudioPolicyScenario.SavedEqProfileSupportsIndependentTrackAssignments(owner), expected);
    }

    /// <summary>Rejects missing and overwritten media observations during named profile assignment.</summary>
    /// <remarks>2026-12-26: FR-PLAYBACKPROFILE-001#ac-eq-profiles and TEST-PLAYBACKPROFILE-001 require both known files.</remarks>
    [Theory]
    [InlineData(nameof(NativeAudioDefect.OmitsEqSourceDigest), "Observe source and generated media digests")]
    [InlineData(nameof(NativeAudioDefect.OmitsEqMediaDigests), "Observe source and generated media digests")]
    [InlineData(nameof(NativeAudioDefect.ReturnsEqDigestPlaceholders), "Observe source and generated media digests")]
    [InlineData(nameof(NativeAudioDefect.RewritesMediaOnEqAssignment), "Named EQ preserves original and generated bytes")]
    public Task SavedEqProfileRejectsWrongMediaReadback(string defect, string expected) =>
        VerifyFault(() => NativeAudioPolicyScenario.SavedEqProfileSupportsIndependentTrackAssignments(
            new NativeAudioPolicyMockOwner(Enum.Parse<NativeAudioDefect>(defect))), expected);

    /// <summary>Rejects wrong timing, dropped prepared offsets, strict bounds, and ignored Auto Fade disablement.</summary>
    /// <remarks>2026-12-29: Add discriminating controls for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-30: Reject deferring a stored offset because a playable successor is shorter.</remarks>
    [Theory]
    [InlineData(nameof(NativeAudioDefect.FadeFromStart), "fade starts at the exact expected outgoing position")]
    [InlineData(nameof(NativeAudioDefect.DropsPreparedFadeOffset), "fade starts at the exact expected outgoing position")]
    [InlineData(nameof(NativeAudioDefect.DefersForShorterSuccessor), "fade starts at the exact expected outgoing position")]
    [InlineData(nameof(NativeAudioDefect.RejectsZeroFadeOffset), "saving the inclusive zero offset succeeds")]
    [InlineData(nameof(NativeAudioDefect.RejectsFullDurationFadeOffset), "saving the inclusive full-duration offset succeeds")]
    [InlineData(nameof(NativeAudioDefect.IgnoresAutoFadeOff), "fade requires automatic mode, a playing track, the expected position and a playable successor")]
    [InlineData(nameof(NativeAudioDefect.FadesWithoutPlayableSuccessor), "fade requires automatic mode, a playing track, the expected position and a playable successor")]
    [InlineData(nameof(NativeAudioDefect.KeepsClearedFade), "fade requires automatic mode, a playing track, the expected position and a playable successor")]
    public async Task CrossfadeAssertionRejectsWrongTiming(string defect, string expected)
    {
        var owner = new NativeAudioPolicyMockOwner(Enum.Parse<NativeAudioDefect>(defect));
        await VerifyFault(() => NativeAudioBehaviorScenario.CrossfadeOffsetStartsAtExpectedPosition(owner), expected);
    }

    /// <summary>Verifies independent stored offsets for two outgoing tracks in the same album.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001.</remarks>
    [Fact]
    public Task CrossfadeOffsetsStayWithOutgoingTrack() =>
        NativeAudioBehaviorScenario.CrossfadeOffsetsStayWithOutgoingTrack(new NativeAudioPolicyMockOwner());

    /// <summary>Requires the same scenario to reject cross-track scope and clearing failures.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001.</remarks>
    [Theory]
    [InlineData(nameof(NativeAudioDefect.SharesAlbumFadeOffset), "the unsaved track must not inherit another track offset")]
    [InlineData(nameof(NativeAudioDefect.ClearsAllFadeOffsets), "clearing one outgoing track preserves the other track offset")]
    public async Task CrossfadeAssertionRejectsWrongTrackScope(string defect, string expected)
    {
        var owner = new NativeAudioPolicyMockOwner(Enum.Parse<NativeAudioDefect>(defect));
        await VerifyFault(() => NativeAudioBehaviorScenario.CrossfadeOffsetsStayWithOutgoingTrack(owner), expected);
    }

    [Theory]
    [InlineData(nameof(NativeAudioDefect.ClaimsUnverifiedBypass))]
    [InlineData(nameof(NativeAudioDefect.AcceptsForeignBypass))]
    [InlineData(nameof(NativeAudioDefect.DropsVerificationFailure))]
    [InlineData(nameof(NativeAudioDefect.AcceptsFailedVerification))]
    [InlineData(nameof(NativeAudioDefect.AcceptsOtherBackendBypass))]
    [InlineData(nameof(NativeAudioDefect.CarriesOldBackendVerification))]
    public async Task ProcessingAssertionRejectsWrongEndpointProof(string defect)
    {
        var owner = new NativeAudioPolicyMockOwner(Enum.Parse<NativeAudioDefect>(defect));
        var expected = defect switch
        {
            nameof(NativeAudioDefect.DropsVerificationFailure) or nameof(NativeAudioDefect.AcceptsFailedVerification) =>
                "explicit backend verification failure is observable and leaves requested bypass inactive",
            nameof(NativeAudioDefect.AcceptsOtherBackendBypass) => "an earlier backend cannot verify bypass for the same endpoint and stream",
            nameof(NativeAudioDefect.CarriesOldBackendVerification) => "switching only the backend invalidates its previous verification",
            _ => "active bypass requires confirmation for the current app stream and endpoint"
        };
        await VerifyFault(() => NativeAudioBehaviorScenario.OutputProcessingReportsVerifiedCapability(owner), expected);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task OutputProcessingPreservesAppEqualizerAndLeveling(bool equalizer, bool leveling) =>
        NativeAudioBehaviorScenario.OutputProcessingPreservesAppProcessing(new NativeAudioPolicyMockOwner(), equalizer, leveling);

    [Theory]
    [InlineData(nameof(NativeAudioDefect.DisablesLevelingOnBypass), "system bypass preserves the independently read leveling policy")]
    [InlineData(nameof(NativeAudioDefect.DropsGainDuringBypass), "system bypass preserves leveling gain sent to the renderer")]
    [InlineData(nameof(NativeAudioDefect.DisablesEqualizerOnStaleProof), "system bypass preserves the independently read app EQ enable setting")]
    [InlineData(nameof(NativeAudioDefect.DropsEqualizerDuringBypass), "system bypass preserves the independently resolved EQ sent to the renderer")]
    [InlineData(nameof(NativeAudioDefect.ChangesLevelingOnFailedProof), "system bypass preserves the independently read leveling policy")]
    public Task OutputProcessingPreservesAppEqualizerAndLevelingRejectsWrongSideEffect(string defect, string expected) =>
        VerifyFault(() => NativeAudioBehaviorScenario.OutputProcessingPreservesAppProcessing(
            new NativeAudioPolicyMockOwner(Enum.Parse<NativeAudioDefect>(defect)), equalizer: true, leveling: true), expected);

    private static async Task VerifyFault(Func<Task> operation, string expected)
    {
        var failure = await Assert.ThrowsAnyAsync<XunitException>(operation);
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
    }
}
