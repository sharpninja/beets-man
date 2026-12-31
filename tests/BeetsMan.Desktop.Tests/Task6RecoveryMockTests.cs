using BeetsMan.Desktop.Application.Playback;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Discriminates the verified optical and video recovery outcomes before binding them to the application.</summary>
public sealed class Task6RecoveryMockTests
{
    /// <summary>Rejects hidden Manual leakage, catalog-scoped optical choices, and drive-specific occurrence identity.</summary>
    /// <remarks>2026-12-30: Prove TEST-PLAYQUEUE-001#ac-optical-same-session-binding against checked and incorrect observations.</remarks>
    [Fact]
    public void SameSessionOpticalReopenRejectsForeignManualRows()
    {
        var session = Guid.NewGuid();
        var manual = Guid.NewGuid();
        var discTrack = Guid.NewGuid();
        const string layout = "disc-layout";
        var mock = new Task6RecoveryAssertions.OpticalObservation(session, [], [manual], layout, "drive-two", discTrack,
            [true, false, true], [true, true, true], "playback-manual-catalog-unresolved");
        Verify(mock);
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { Session = Guid.NewGuid() }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { ProjectedManualEntries = [manual] }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { RetainedManualEntries = [] }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { ManualSwitchConflict = null }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { Drive = "drive-one" }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { UncheckedOccurrence = Guid.NewGuid() }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { Checks = [true, true, true] }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { ChangedLayoutChecks = [true, false, true] }));

        void Verify(Task6RecoveryAssertions.OpticalObservation receipt) =>
            Task6RecoveryAssertions.VerifyOptical(receipt, session, manual, layout, discTrack);
    }

    /// <summary>Rejects stale candidates, skipped lookups, and changes to audio during repeated lookup failures.</summary>
    /// <remarks>2026-12-30: Prove TEST-MUSICVIDEO-001#ac-video-repeat-lookup-binding before exercising the mounted chooser.</remarks>
    [Theory]
    [InlineData("The video provider is offline.", TransportStatus.Playing)]
    [InlineData("No matching videos were found.", TransportStatus.Paused)]
    public void VideoLookupRepeatsFailureThroughDoneAndReopenBeforeRecovery(string reason, TransportStatus status)
    {
        var recording = Guid.NewGuid();
        var entry = Guid.NewGuid();
        var position = TimeSpan.FromSeconds(24);
        var failure = new Task6RecoveryAssertions.VideoObservation(1, reason, false, recording, entry, position, status, 0);
        var repeated = failure with { LookupCount = 2 };
        var recovered = failure with { LookupCount = 3, Text = "Choose a video to play.", CandidatesVisible = true };
        Task6RecoveryAssertions.VerifyLookup(failure, 1, reason, false, recording, entry, position, status);
        VerifyRetry(repeated);
        Task6RecoveryAssertions.VerifyLookup(recovered, 3, "Choose a video to play.", true, recording, entry, position, status);
        Assert.ThrowsAny<XunitException>(() => VerifyRetry(failure));
        Assert.ThrowsAny<XunitException>(() => VerifyRetry(repeated with { Text = "Choose a video to play.", CandidatesVisible = true }));
        Assert.ThrowsAny<XunitException>(() => VerifyRetry(repeated with { TransportCommands = 1 }));
        Assert.ThrowsAny<XunitException>(() => VerifyRetry(repeated with { Recording = Guid.NewGuid() }));
        Assert.ThrowsAny<XunitException>(() => VerifyRetry(repeated with { Entry = Guid.NewGuid() }));
        Assert.ThrowsAny<XunitException>(() => VerifyRetry(repeated with { Position = TimeSpan.Zero }));
        Assert.ThrowsAny<XunitException>(() => VerifyRetry(repeated with { Status = TransportStatus.Stopped }));

        void VerifyRetry(Task6RecoveryAssertions.VideoObservation receipt) =>
            Task6RecoveryAssertions.VerifyLookup(receipt, 2, reason, false, recording, entry, position, status);
    }
}
