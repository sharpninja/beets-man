using BeetsMan.Desktop.Application.Playback;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Verifies the mounted Track Details save and reload observations from the player and owning repositories.</summary>
/// <remarks>2026-12-29: Bind TEST-PLAYBACKPROFILE-001#ac-mounted-direct-write-denial and ac-mounted-playback-reload-save.</remarks>
internal static class TrackDetailsSaveAssertions
{
    /// <summary>Captures the exact underlying player occurrence and transport side effects.</summary>
    internal sealed record Player(Guid? Occurrence, Guid? Recording, TransportStatus Status, TimeSpan Position, int TransportCalls);

    /// <summary>Captures independently observed native and local playback-option revisions.</summary>
    internal sealed record Owners(long NativeRevision, int NativePublications, long OptionsRevision, long? FadeTicks);

    /// <summary>Requires that the paused player and the saved owner state match the expected operation result.</summary>
    internal static void Verify(Player baseline, Player observed, Owners expectedOwners, Owners observedOwners)
    {
        Assert.Equal(TransportStatus.Paused, baseline.Status);
        Assert.NotNull(baseline.Occurrence);
        Assert.NotNull(baseline.Recording);
        Assert.Equal(baseline, observed);
        Assert.Equal(expectedOwners, observedOwners);
    }
}
