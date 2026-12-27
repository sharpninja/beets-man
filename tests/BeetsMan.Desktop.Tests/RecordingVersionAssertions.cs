using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Compares resolved recording evidence shared by the fake and later real Task 5 tests.</summary>
/// <remarks>2026-12-12: FR-TRACKVERSION-001, TR-TRACKVERSION-ARCH-001 and TEST-TRACKVERSION-001.
/// See use case 20033 and the approved Versions storyboard.</remarks>
internal static class RecordingVersionAssertions
{
    internal enum Mode { Automatic, Concert, Studio, Karaoke }
    internal enum Classification { Studio, LivePerformance, Karaoke, Unknown }
    internal enum DecisionStatus { Playing, Offered, Unavailable, Cancelled }
    internal enum Stage { FindItem, FindAlbum, FindVersions, ConfirmLink, SavePreference, OpenPreference, Disclose, PrepareFile }

    internal sealed record Scope(string LibraryId, string LocalCatalogId);
    internal sealed record Occurrence(string EntryId, string TrackId, Scope Scope, string? AlbumContextId);
    internal sealed record NativeFile(Scope Scope, string TrackId, string RecordingId, string AlbumId, string Path, string Sha256);
    internal sealed record Decision(Occurrence Occurrence, Mode RequestedMode, DecisionStatus Status, string Reason, NativeFile? Selected);
    internal sealed record Effect(Stage Stage, Scope Scope, string Value);
    internal sealed record Report(Occurrence[] Queue, Decision[] Decisions, Effect[] Effects, NativeFile[] Records, string? SavedPreference);
    internal sealed record Mark(string EntryId, Scope Scope, string TrackId, string RecordingId, Classification Classification);
    internal sealed record ClassificationState(Classification Classification, bool Verified);
    internal sealed record ListenerMarkJourney(Mark[] Requests, bool Accepted, ClassificationState Before,
        ClassificationState Reopened, ClassificationState Decoy, Report BeforeMark, Report AfterMark);

    internal static void VerifyListenerMark(ListenerMarkJourney observed, Mark expected, Report before, Report after)
    {
        Assert.True(observed.Before == new ClassificationState(Classification.Unknown, false) &&
            observed.BeforeMark.Decisions.Single().Status == DecisionStatus.Offered,
            "A title alone cannot make the recording eligible for Concert.");
        Verify(before, observed.BeforeMark);
        Assert.True(observed.Requests.SequenceEqual([expected]), "Mark the exact linked recording for the selected occurrence.");
        Assert.True(observed.Accepted && observed.Reopened == new ClassificationState(Classification.LivePerformance, true),
            "Reopen the verified listener classification for the selected recording.");
        Assert.Equal(new ClassificationState(Classification.LivePerformance, false), observed.Decoy);
        Assert.True(observed.AfterMark.Decisions.Single() == after.Decisions.Single(),
            "Concert must play the exact newly verified recording for the unchanged occurrence.");
        Verify(after, observed.AfterMark);
    }

    internal static void Verify(Report expected, Report observed)
    {
        Assert.True(expected.Queue.SequenceEqual(observed.Queue), "Queue order, identity and explicit or absent album context must be preserved.");
        Assert.True(expected.Records.SequenceEqual(observed.Records), "Native records, album ownership, distinct files and content hashes must be preserved.");
        Assert.True(expected.SavedPreference == observed.SavedPreference, "The confirmed saved preference must survive restart and unavailable media.");
        Assert.True(expected.Decisions.Length == observed.Decisions.Length, "Each requested decision and fallback confirmation must be observed.");
        for (var index = 0; index < expected.Decisions.Length; index++)
        {
            var wanted = expected.Decisions[index];
            var actual = observed.Decisions[index];
            Assert.True(wanted.Occurrence == actual.Occurrence, "Resolve the exact occurrence, library, catalog and separate album context.");
            Assert.True(wanted.RequestedMode == actual.RequestedMode && wanted.Status == actual.Status && wanted.Reason == actual.Reason,
                "Mode, visible fallback reason and confirmation status must match.");
            Assert.True(wanted.Selected == actual.Selected, "Play or offer the exact native recording file, scoped path and content hash.");
        }
        Assert.True(expected.Effects.SequenceEqual(observed.Effects), "Scoped Item, Album and file effects must preserve their exact order and fallback disclosure.");
    }
}
