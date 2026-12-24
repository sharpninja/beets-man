using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the exact reviewed disc, encoding, files and native import for a CD job.</summary>
/// <remarks>2026-12-12: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
internal static class ReviewedDiscRipAssertions
{
    internal enum Path { Original, Reissue, Partial, Interrupted, EncoderRetry, Embedded }
    internal enum Phase { ChooseRelease, CompleteTags, ManualTagsRequired, Review, EncoderUnavailable, Interrupted, Verified, ImportReview, Completed, OutputRejected }
    internal enum FileState { VerifiedStaged, DiscardedIncomplete, Published, Imported, Rejected }
    internal enum Event { Encode, VerifyFile, Discard, Publish, StageNativeImport, Import, ReadNative }

    internal sealed record Tag(int Number, string Title, string Artist, string Album, string AlbumArtist);
    internal sealed record Candidate(Guid ReleaseId, int Year, string Album, int Matches);
    internal sealed record DiscTrack(int Number, int StartSector, int SectorCount, string AudioDigest);
    internal sealed record Disc(string Identity, string Drive, DiscTrack[] Tracks);
    internal sealed record EncodingChoice(string Directory, string Format, string Encoder, int Compression);
    internal sealed record ReviewedOutput(Tag Tag, string File, string AudioDigest, FileState State);
    internal sealed record Operation(Event Kind, int Track, string File);
    internal sealed record View(Guid JobId, string DiscIdentity, Phase Phase, string Source, Guid? ReleaseId, Tag[] ReviewedTags,
        EncodingChoice Settings, string? Issue, ReviewedOutput[] Files, ImportChoiceKind? NativeMetadataChoice = null);
    internal sealed record Journey(Disc Before, Disc Reopened, Candidate[] Candidates, View Initial, View Review, View? Failure,
        View Verified, View NativeReview, View Completed, Operation[] BeforeApproval, Operation[] AtFailure,
        Operation[] BeforeNativeApproval, Operation[] FinalOperations, string[] ProviderLookups, Tag[] ManualEdits);

    internal static readonly Guid OriginalId = Guid.Parse("5ab7fed5-2d65-4c10-85c0-6fdbc2625e65");
    internal static readonly Guid ReissueId = Guid.Parse("601f5b0e-7a08-4d66-9e95-5fd9fdd4c923");
    internal static readonly EncodingChoice ApprovedEncoding = new("~/Music/Intake", "FLAC", "flac", 5);
    internal const string Artist = "Aster and the Coast";
    internal const string Guest = "Aster and the Coast feat. Mae Fox";
    internal const string DiscId = "fixture-disc-open-water";

    internal static void Verify(Path path, Journey observed)
    {
        Assert.NotEqual(Guid.Empty, observed.Review.JobId);
        Assert.Equal((DiscId, observed.Before.Drive), (observed.Reopened.Identity, observed.Reopened.Drive));
        Assert.Equal(observed.Before.Tracks, observed.Reopened.Tracks);
        Assert.Equal([1, 2], observed.Before.Tracks.Select(track => track.Number));
        Assert.All(observed.Before.Tracks, track =>
        {
            Assert.True(track.SectorCount > 0);
            Assert.False(string.IsNullOrWhiteSpace(track.AudioDigest));
        });
        Assert.Equal(observed.Before.Tracks[0].StartSector + observed.Before.Tracks[0].SectorCount, observed.Before.Tracks[1].StartSector);
        Assert.Empty(observed.BeforeApproval);
        Assert.Empty(observed.Initial.Files);
        Assert.Empty(observed.Review.Files);

        var embedded = path == Path.Embedded;
        var reissue = path == Path.Reissue;
        var partial = path == Path.Partial;
        Assert.Equal(embedded ? "Embedded tags only" : "MusicBrainz", observed.Initial.Source);
        Assert.Equal(partial ? Phase.CompleteTags : embedded ? Phase.ManualTagsRequired : Phase.ChooseRelease, observed.Initial.Phase);
        if (partial)
        {
            Assert.Equal(new Candidate(OriginalId, 2024, "Open Water", 1), Assert.Single(observed.Candidates));
            Assert.Equal(1, Assert.Single(observed.Initial.ReviewedTags).Number);
        }
        else if (!embedded)
            Assert.Equal([new(OriginalId, 2024, "Open Water", 2), new(ReissueId, 2026, "Open Water (Reissue)", 2)], observed.Candidates);

        var album = reissue ? "Open Water (Reissue)" : "Open Water";
        Tag[] expected = [new(1, "Night Drive", Artist, album, Artist), new(2, reissue ? "Full Tide (Reissue Mix)" : "Full Tide", Guest, album, Artist)];
        if (partial)
            Assert.Equal(expected[0], Assert.Single(observed.Initial.ReviewedTags));
        if (embedded)
            VerifyManualFallback(observed, expected);
        Assert.Equal(Phase.Review, observed.Review.Phase);
        Assert.Equal(embedded ? null : reissue ? ReissueId : OriginalId, observed.Review.ReleaseId);
        Assert.Equal(expected, observed.Review.ReviewedTags);
        Assert.Equal(ApprovedEncoding, observed.Review.Settings);
        Assert.All(new[] { observed.Initial, observed.Verified, observed.NativeReview, observed.Completed }, view =>
        {
            Assert.Equal(observed.Review.JobId, view.JobId);
            Assert.Equal(DiscId, view.DiscIdentity);
            Assert.Equal(observed.Review.Source, view.Source);
        });
        Assert.All(new[] { observed.Verified, observed.NativeReview, observed.Completed }, view =>
        {
            Assert.Equal(observed.Review.ReleaseId, view.ReleaseId);
            Assert.Equal(expected, view.ReviewedTags);
            Assert.Equal(ApprovedEncoding, view.Settings);
        });

        if (path is Path.Interrupted or Path.EncoderRetry)
            VerifyFailure(path, observed, expected);
        else
        {
            Assert.Null(observed.Failure);
            Assert.Empty(observed.AtFailure);
        }

        var count = path == Path.Interrupted ? 1 : 2;
        Assert.Equal(Phase.Verified, observed.Verified.Phase);
        Assert.Equal(Phase.ImportReview, observed.NativeReview.Phase);
        Assert.Equal(Phase.Completed, observed.Completed.Phase);
        VerifyFiles(observed.Verified.Files, expected[..count], observed.Before, FileState.Published);
        VerifyFiles(observed.NativeReview.Files, expected[..count], observed.Before, FileState.Published);
        VerifyFiles(observed.Completed.Files, expected[..count], observed.Before, FileState.Imported);
        Assert.Equal(ImportChoiceKind.KeepTags, observed.NativeReview.NativeMetadataChoice);
        var beforeApprove = observed.BeforeNativeApproval;
        Assert.DoesNotContain(beforeApprove, item => item.Kind is Event.Import or Event.ReadNative);
        var acceptance = observed.FinalOperations;
        Assert.Equal(beforeApprove, acceptance.Take(beforeApprove.Length));
        VerifyTrackEvents(acceptance, Event.VerifyFile, expected[..count]);
        VerifyTrackEvents(acceptance, Event.Publish, expected[..count]);
        VerifyTrackEvents(acceptance, Event.StageNativeImport, expected[..count]);
        VerifyTrackEvents(acceptance, Event.Import, expected[..count]);
        VerifyTrackEvents(acceptance, Event.ReadNative, expected[..count]);
        foreach (var tag in expected[..count])
        {
            var sequence = Array.FindAll(acceptance, item => item.Track == tag.Number);
            Assert.Equal([Event.Encode, Event.VerifyFile, Event.Publish, Event.StageNativeImport, Event.Import, Event.ReadNative],
                sequence.Select(item => item.Kind));
        }
    }

    /// <summary>Requires explicit manual input when the selected CD has sectors and a TOC but no local tag source.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-explicit-provider and ac-rip-tagged-disc preserve the saved file-tag preference and review the user's exact entries.</remarks>
    private static void VerifyManualFallback(Journey observed, Tag[] expected)
    {
        Assert.True(observed.Initial.ReviewedTags.Length == 0, "The bare disc must begin with empty tag drafts.");
        Assert.True(observed.ProviderLookups.Length == 0, "The bare disc must make no provider lookup.");
        Assert.Empty(observed.Candidates);
        Assert.Null(observed.Initial.ReleaseId);
        Assert.Equal("Embedded tags only cannot identify audio CDs.", observed.Initial.Issue);
        Assert.Equal(expected, observed.ManualEdits);
    }

    private static void VerifyFailure(Path path, Journey observed, Tag[] expected)
    {
        var failure = Assert.IsType<View>(observed.Failure);
        Assert.Equal((observed.Review.JobId, observed.Review.DiscIdentity, observed.Review.ReleaseId, ApprovedEncoding),
            (failure.JobId, failure.DiscIdentity, failure.ReleaseId, failure.Settings));
        Assert.Equal(expected, failure.ReviewedTags);
        if (path == Path.EncoderRetry)
        {
            Assert.Equal(Phase.EncoderUnavailable, failure.Phase);
            Assert.Equal("flac unavailable", failure.Issue);
            Assert.Empty(failure.Files);
            Assert.Empty(observed.AtFailure);
            return;
        }
        Assert.Equal(Phase.Interrupted, failure.Phase);
        Assert.Equal("Drive disconnected", failure.Issue);
        Assert.Equal([FileState.VerifiedStaged, FileState.DiscardedIncomplete], failure.Files.Select(item => item.State));
        VerifyFiles([failure.Files[0]], expected[..1], observed.Before, FileState.VerifiedStaged);
        Assert.Equal(expected[1], failure.Files[1].Tag);
        Assert.Empty(failure.Files[1].AudioDigest);
        Assert.DoesNotContain(observed.AtFailure, item => item.Kind is Event.Publish or Event.StageNativeImport or Event.Import);
        Assert.Equal([Event.Encode, Event.VerifyFile, Event.Encode, Event.Discard], observed.AtFailure.Select(item => item.Kind));
    }

    private static void VerifyFiles(ReviewedOutput[] files, Tag[] approved, Disc disc, FileState state)
    {
        Assert.Equal(approved, files.Select(file => file.Tag));
        Assert.All(files, file =>
        {
            Assert.Equal(FileName(file.Tag), file.File);
            Assert.Equal(Assert.Single(disc.Tracks, track => track.Number == file.Tag.Number).AudioDigest, file.AudioDigest);
            Assert.Equal(state, file.State);
        });
    }

    private static void VerifyTrackEvents(Operation[] operations, Event kind, Tag[] expected) =>
        Assert.Equal(expected.Select(tag => new Operation(kind, tag.Number, FileName(tag))), operations.Where(item => item.Kind == kind));

    internal static string FileName(Tag tag) => FormattableString.Invariant($"{tag.Number:00} {tag.Title}.flac");

    internal static bool MatchesReviewedOutput(ReviewedOutput observed, Tag reviewed, string expectedAudioDigest) =>
        observed.Tag == reviewed && string.Equals(observed.File, FileName(reviewed), StringComparison.Ordinal) &&
        string.Equals(observed.AudioDigest, expectedAudioDigest, StringComparison.Ordinal);

    /// <summary>Distinguishes a present but disabled import action from a structurally missing action.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind retain native import review after the publication write completes.</remarks>
    internal static void VerifyImportActionState(bool expectedVisible, bool expectedEnabled, bool visible, bool enabled)
    {
        Assert.True(visible == expectedVisible, expectedVisible
            ? "The eligible import action must remain present while its owning write is held."
            : "A job without an import offer or review draft must not display the import action.");
        Assert.True(enabled == expectedEnabled, expectedEnabled
            ? "The existing import action must enable when the owning write is released."
            : "The import action must honor the owning command's disabled state.");
    }
}
