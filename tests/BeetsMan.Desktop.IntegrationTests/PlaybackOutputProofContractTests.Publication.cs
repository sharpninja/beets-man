using BeetsMan.Desktop.Application.Playback;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class PlaybackOutputProofContractTests
{
    /// <summary>Proves the live Settings observation can distinguish both wrong publications and silent owner changes.</summary>
    /// <remarks>2026-12-30: Establish the mock oracles for TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
    [Theory]
    [InlineData("backend")]
    [InlineData("endpoint")]
    [InlineData("stream")]
    public void OutputFailurePublicationRejectsStaleResultsAndIndependentOwnerChanges(string foreignIdentity)
    {
        var current = new PlaybackOutputEndpoint("WASAPI", "selected-dac", Guid.NewGuid(), "Studio DAC", true);
        var stale = foreignIdentity switch
        {
            "backend" => current with { BackendId = "retired-backend" },
            "endpoint" => current with { EndpointId = "retired-endpoint" },
            "stream" => current with { StreamId = Guid.NewGuid() },
            _ => throw new ArgumentOutOfRangeException(nameof(foreignIdentity))
        };
        var active = new PlaybackOutputProcessingSnapshot(current, true, PlaybackOutputProcessingState.Active, false);
        var rejected = active with { State = PlaybackOutputProcessingState.Requested, VerificationFailed = true };
        var owner = new SettingsProofOwner(true, true, 0.64f,
            new(DeckId.A, Guid.NewGuid(), "Track EQ", PlaybackProfileSource.Track, false), Guid.NewGuid());
        var expected = new SettingsProofPublication(active, "Bypass active for Beets Man on Studio DAC.",
            owner, [], rejected, "The active output could not verify bypass.", owner, [rejected]);

        VerifyProofPublication(current, owner, expected);
        Reject(expected with { StaleCard = rejected with { Endpoint = stale } });
        Reject(expected with { StalePublications = [rejected, active] });
        Reject(expected with { StaleOwner = owner with { LevelingEnabled = false } });
        Reject(expected with { StaleOwner = owner with { AppliedGain = 1 } });
        Reject(expected with { CurrentCard = active });
        Reject(expected with { CurrentStatus = expected.StaleStatus });
        Reject(expected with { CurrentOwner = owner with { Equalizer = null } });
        Reject(expected with { CurrentOwner = owner with { Occurrence = Guid.NewGuid() } });
        Reject(expected with { CurrentPublications = [] });
        Reject(expected with { CurrentPublications = [rejected, rejected] });

        void Reject(SettingsProofPublication mutation) =>
            Assert.ThrowsAny<XunitException>(() => VerifyProofPublication(current, owner, mutation));
    }

    /// <summary>Verifies live publication once while preserving the independent owner before any caller asks for a refresh.</summary>
    /// <remarks>2026-12-30: Share these observations with production Settings under TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
    internal static void VerifyProofPublication(PlaybackOutputEndpoint current, SettingsProofOwner expectedOwner,
        SettingsProofPublication observation)
    {
        var active = new PlaybackOutputProcessingSnapshot(current, true, PlaybackOutputProcessingState.Active, false);
        var rejected = active with { State = PlaybackOutputProcessingState.Requested, VerificationFailed = true };
        Assert.Equal(active, observation.StaleCard);
        Assert.Equal($"Bypass active for Beets Man on {current.DisplayName}.", observation.StaleStatus);
        Assert.Equal(expectedOwner, observation.StaleOwner);
        Assert.Empty(observation.StalePublications);
        Assert.Equal(rejected, observation.CurrentCard);
        Assert.Equal("The active output could not verify bypass.", observation.CurrentStatus);
        Assert.Equal(expectedOwner, observation.CurrentOwner);
        Assert.Equal(rejected, Assert.Single(observation.CurrentPublications));
    }

    /// <summary>Captures durable intent and independent mixer and transport readback.</summary>
    /// <remarks>2026-12-30: Verify TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication without inferring owner state from the card.</remarks>
    internal sealed record SettingsProofOwner(bool Requested, bool LevelingEnabled, float AppliedGain,
        AppliedPlaybackEqualizer? Equalizer, Guid Occurrence);

    /// <summary>Captures the card, independent owner, and emitted snapshots after each completed proof.</summary>
    /// <remarks>2026-12-30: Distinguish late and current proof publications for TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
    internal sealed record SettingsProofPublication(PlaybackOutputProcessingSnapshot StaleCard, string StaleStatus,
        SettingsProofOwner StaleOwner, PlaybackOutputProcessingSnapshot[] StalePublications,
        PlaybackOutputProcessingSnapshot CurrentCard, string CurrentStatus, SettingsProofOwner CurrentOwner,
        PlaybackOutputProcessingSnapshot[] CurrentPublications);
}
