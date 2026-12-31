using BeetsMan.Desktop.Application.Playback;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Shares source isolation and retry observations between Task 6 mock and production-bound tests.</summary>
internal static class Task6RecoveryAssertions
{
    /// <summary>Captures the optical reopen and the foreign Manual queue fence.</summary>
    internal sealed record OpticalObservation(Guid Session, Guid[] ProjectedManualEntries, Guid[] RetainedManualEntries,
        string Layout, string Drive, Guid UncheckedOccurrence, bool[] Checks, bool[] ChangedLayoutChecks, string? ManualSwitchConflict);

    /// <summary>Verifies source-scoped choices and continued isolation of foreign Manual occurrences.</summary>
    /// <remarks>2026-12-30: Bind TEST-PLAYQUEUE-001#ac-optical-same-session-binding to the same desktop session.</remarks>
    internal static void VerifyOptical(OpticalObservation observed, Guid session, Guid manualEntry, string layout, Guid uncheckedOccurrence)
    {
        Assert.Equal(session, observed.Session);
        Assert.Empty(observed.ProjectedManualEntries);
        Assert.Equal(new[] { manualEntry }, observed.RetainedManualEntries);
        Assert.Equal(layout, observed.Layout);
        Assert.Equal("drive-two", observed.Drive);
        Assert.Equal(uncheckedOccurrence, observed.UncheckedOccurrence);
        Assert.Equal(new[] { true, false, true }, observed.Checks);
        Assert.Equal(new[] { true, true, true }, observed.ChangedLayoutChecks);
        Assert.Equal("playback-manual-catalog-unresolved", observed.ManualSwitchConflict);
    }

    /// <summary>Captures the identity, visible decisions, and local transport after a real or scripted video lookup.</summary>
    internal sealed record VideoObservation(int LookupCount, string? Text, bool CandidatesVisible, Guid Recording,
        Guid? Entry, TimeSpan Position, TransportStatus Status, int TransportCommands);

    /// <summary>Verifies one of the failed lookups or the subsequent successful lookup without local audio changes.</summary>
    /// <remarks>2026-12-30: Share the retry assertions for TEST-MUSICVIDEO-001#ac-video-repeat-lookup-binding.</remarks>
    internal static void VerifyLookup(VideoObservation observed, int lookupCount, string text, bool candidatesVisible,
        Guid recording, Guid? entry, TimeSpan position, TransportStatus status)
    {
        Assert.Equal(lookupCount, observed.LookupCount);
        Assert.Equal(text, observed.Text);
        Assert.Equal(candidatesVisible, observed.CandidatesVisible);
        Assert.Equal(recording, observed.Recording);
        Assert.Equal(entry, observed.Entry);
        Assert.Equal(position, observed.Position);
        Assert.Equal(status, observed.Status);
        Assert.Equal(0, observed.TransportCommands);
    }
}
