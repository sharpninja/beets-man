using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;
using Contract = BeetsMan.Testing.ReviewedDiscRipAssertions;
using static BeetsMan.Testing.ReviewedDiscRipAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Drives independent optical disc, tag verification and native handoff fixtures.</summary>
/// <remarks>2026-12-12: Exercise the approved Task 4 disc routes before the production ports are implemented.</remarks>
public sealed class ReviewedDiscRipMockTests
{
    private static readonly Candidate Original = new(OriginalId, 2024, "Open Water", 2);
    private static readonly Candidate Reissue = new(ReissueId, 2026, "Open Water (Reissue)", 2);

    [Theory]
    [InlineData("Linux", "Original")]
    [InlineData("Windows", "Original")]
    [InlineData("Linux", "Reissue")]
    [InlineData("Windows", "Reissue")]
    [InlineData("Linux", "Partial")]
    [InlineData("Windows", "Partial")]
    [InlineData("Linux", "Interrupted")]
    [InlineData("Windows", "Interrupted")]
    [InlineData("Linux", "EncoderRetry")]
    [InlineData("Windows", "EncoderRetry")]
    [InlineData("Linux", "Embedded")]
    [InlineData("Windows", "Embedded")]
    public void RipDiscWithReviewedCompilationTags(string platform, string route)
    {
        var path = Enum.Parse<Contract.Path>(route);
        var observed = Exercise(path, platform, "");
        Assert.Equal(platform == "Linux" ? "drives/linux/sr0" : "drives/windows/d", observed.Before.Drive);
        Verify(path, observed);
    }

    [Theory]
    [InlineData("Original", "auto-selects-release")]
    [InlineData("Partial", "fills-partial-match")]
    [InlineData("Reissue", "substitutes-release")]
    [InlineData("Reissue", "loses-compilation-artist")]
    [InlineData("Original", "writes-track-artist-as-album-artist")]
    [InlineData("Original", "omits-readback")]
    [InlineData("Original", "retags-during-import")]
    [InlineData("Original", "offers-unreviewed-file")]
    [InlineData("Interrupted", "publishes-without-approval")]
    [InlineData("Interrupted", "includes-incomplete")]
    [InlineData("Interrupted", "publishes-twice")]
    [InlineData("Original", "imports-before-approval")]
    [InlineData("Original", "changes-disc")]
    [InlineData("EncoderRetry", "replaces-failed-job")]
    [InlineData("EncoderRetry", "resets-reviewed-encoding")]
    public void RipDiscWithReviewedCompilationTagsRejectsUnsafeObservedBehavior(string route, string fault)
    {
        var path = Enum.Parse<Contract.Path>(route);
        var observed = Exercise(path, "Linux", fault);
        Assert.ThrowsAny<XunitException>(() => Verify(path, observed));
    }

    /// <summary>Rejects false local tags or an unapproved network lookup for a bare audio disc.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind protect the manual fallback.</remarks>
    [Theory]
    [InlineData("prefills-bare-disc", "The bare disc must begin with empty tag drafts.")]
    [InlineData("looks-up-bare-disc", "The bare disc must make no provider lookup.")]
    public void BareDiscManualFallbackRejectsPhantomTagsOrNetworkLookup(string fault, string rejection)
    {
        var observed = Exercise(Contract.Path.Embedded, "Linux", fault);
        var failure = Assert.ThrowsAny<XunitException>(() => Verify(Contract.Path.Embedded, observed));
        Assert.Contains(rejection, failure.Message, StringComparison.Ordinal);
    }

    private static Journey Exercise(Contract.Path path, string platform, string fault)
    {
        var device = new OpticalDisc(platform);
        var persisted = new JobJournal();
        var files = new OutputOwner(fault) { FlacAvailable = path != Contract.Path.EncoderRetry };
        var releases = new ReleaseProvider();
        var workflow = new RipWorkflow(device, persisted, files, releases, fault);
        var disc = device.ReadDisc();
        var (candidates, initial) = workflow.Identify(path);
        Tag[] manualEdits = [];
        if (path == Contract.Path.Embedded)
        {
            workflow.EnterManualTag(new(1, "Night Drive", Artist, "Open Water", Artist));
            workflow.EnterManualTag(new(2, "Full Tide", Guest, "Open Water", Artist));
            manualEdits = workflow.ReadManualEdits();
        }
        var review = workflow.Review(path);
        var before = files.Operations();
        var failed = workflow.Encode(path);
        var atFailure = failed is null ? [] : files.Operations();
        if (path == Contract.Path.EncoderRetry)
        {
            workflow = new(device, persisted, files, releases, fault);
            files.FlacAvailable = true;
            workflow.Retry();
        }
        var verified = workflow.PublishVerified();
        var handoff = workflow.ReviewImport();
        var beforeImport = files.Operations();
        var complete = workflow.ImportReviewed();
        return new(disc, device.ReadDisc(), candidates, initial, review, failed, verified, handoff, complete, before, atFailure, beforeImport,
            files.Operations(), releases.ReadLookups(), manualEdits);
    }

    private sealed class OpticalDisc(string platform)
    {
        private readonly Dictionary<int, byte[]> audio = new() { [1] = [14, 8, 6, 22], [2] = [77, 65, 69, 4, 5] };
        internal byte[] ReadTrack(int track) => audio[track].ToArray();
        internal void ChangeSource() => audio[2][0] = 0;
        internal Disc ReadDisc() => new(DiscId, platform == "Linux" ? "drives/linux/sr0" : "drives/windows/d",
            [new(1, 150, 16950, Digest(audio[1])), new(2, 17100, 17550, Digest(audio[2]))]);
    }

    private sealed class JobJournal
    {
        internal View? Current { get; set; }
    }

    private sealed class ReleaseProvider
    {
        private readonly List<string> lookups = [];

        internal Candidate[] Lookup(string discIdentity, bool partial)
        {
            lookups.Add(discIdentity);
            return partial ? [Original with { Matches = 1 }] : [Original, Reissue];
        }

        internal string[] ReadLookups() => [.. lookups];
    }

    private sealed class RipWorkflow(OpticalDisc device, JobJournal journal, OutputOwner files, ReleaseProvider releases, string fault)
    {
        private readonly List<Tag> manualEdits = [];
        private View Current => journal.Current ?? throw new InvalidOperationException("The current disc job has not been opened.");

        internal (Candidate[] Candidates, View Current) Identify(Contract.Path route)
        {
            var embedded = route == Contract.Path.Embedded;
            var partial = route == Contract.Path.Partial;
            var observedDisc = device.ReadDisc();
            var matches = !embedded || fault == "looks-up-bare-disc" ? releases.Lookup(observedDisc.Identity, partial) : [];
            var phase = embedded ? Phase.ManualTagsRequired : fault == "auto-selects-release" ? Phase.Review : partial ? Phase.CompleteTags : Phase.ChooseRelease;
            var drafts = partial ? Tags(Original)[..1] : [];
            if (embedded && fault == "prefills-bare-disc") drafts = Tags(Original);
            if (partial && fault == "fills-partial-match") drafts = Tags(Original);
            journal.Current = new(Guid.NewGuid(), observedDisc.Identity, phase, embedded ? "Embedded tags only" : "MusicBrainz",
                embedded ? null : partial ? Original.ReleaseId : null, drafts, ApprovedEncoding,
                embedded ? "Embedded tags only cannot identify audio CDs." : null, []);
            return (embedded ? [] : matches, Current);
        }

        internal void EnterManualTag(Tag tag)
        {
            manualEdits.Add(tag);
            var accepted = Current.ReviewedTags.Where(existing => existing.Number != tag.Number).Append(tag).OrderBy(item => item.Number);
            journal.Current = Current with { ReviewedTags = [.. accepted] };
        }

        internal Tag[] ReadManualEdits() => [.. manualEdits];

        internal View Review(Contract.Path route)
        {
            if (route == Contract.Path.Embedded)
            {
                journal.Current = Current with { Phase = Phase.Review, Issue = null };
                return Current;
            }
            var selected = route == Contract.Path.Reissue && fault != "substitutes-release" ? Reissue : Original;
            var tags = route == Contract.Path.Partial
                ? Current.ReviewedTags.Take(1).Append(new(2, "Full Tide", Guest, "Open Water", Artist)).ToArray()
                : Tags(selected);
            journal.Current = Current with { Phase = Phase.Review, ReleaseId = selected.ReleaseId, ReviewedTags = tags };
            return Current;
        }

        internal View? Encode(Contract.Path route)
        {
            if (!files.FlacAvailable)
            {
                journal.Current = Current with { Phase = Phase.EncoderUnavailable, Issue = "flac unavailable" };
                return Current;
            }
            CopyDisc(route == Contract.Path.Interrupted);
            return Current.Phase is Phase.Interrupted or Phase.OutputRejected ? Current : null;
        }

        internal void Retry()
        {
            if (Current.Phase != Phase.EncoderUnavailable || !files.FlacAvailable)
                throw new InvalidOperationException("Only the current unavailable encoder can be retried.");
            if (fault == "replaces-failed-job") journal.Current = Current with { JobId = Guid.NewGuid() };
            if (fault == "resets-reviewed-encoding") journal.Current = Current with { Settings = Current.Settings with { Compression = 1 } };
            CopyDisc(interrupted: false);
        }

        private void CopyDisc(bool interrupted)
        {
            var staged = new List<ReviewedOutput>();
            foreach (var tag in Current.ReviewedTags)
            {
                var data = device.ReadTrack(tag.Number);
                if (interrupted && tag.Number == 2)
                {
                    files.Encode(tag, data[..1]);
                    staged.Add(files.Discard(tag));
                    continue;
                }
                files.Encode(tag, data);
                var source = Assert.Single(device.ReadDisc().Tracks, item => item.Number == tag.Number);
                var output = files.VerifyStaged(tag, source.AudioDigest);
                staged.Add(output);
                if (output.State == FileState.Rejected)
                {
                    journal.Current = Current with { Phase = Phase.OutputRejected, Issue = "Staged output did not match the review", Files = [.. staged] };
                    return;
                }
            }
            journal.Current = Current with { Phase = interrupted ? Phase.Interrupted : Phase.Verified,
                Issue = interrupted ? "Drive disconnected" : null, Files = [.. staged] };
            if (interrupted && fault == "publishes-without-approval") files.Publish(staged[0]);
            if (fault == "changes-disc") device.ChangeSource();
        }

        internal View PublishVerified()
        {
            if (Current.Phase == Phase.OutputRejected) return Current;
            var accepted = Current.Files.Where(file => file.State == FileState.VerifiedStaged || fault == "includes-incomplete")
                .Select(files.Publish).ToArray();
            if (fault == "publishes-twice") files.Publish(accepted[0]);
            journal.Current = Current with { Phase = Phase.Verified, Files = accepted, Issue = null };
            return Current;
        }

        internal View ReviewImport()
        {
            if (Current.Phase == Phase.OutputRejected) return Current;
            var selected = Current.Files.Select(files.StageImport).ToArray();
            if (fault == "imports-before-approval") files.Import(selected[0]);
            journal.Current = Current with { Phase = Phase.ImportReview, Files = selected, NativeMetadataChoice = ImportChoiceKind.KeepTags };
            return Current;
        }

        internal View ImportReviewed()
        {
            if (Current.Phase == Phase.OutputRejected) return Current;
            foreach (var file in Current.Files) files.Import(file);
            journal.Current = Current with { Phase = Phase.Completed, Files = Current.Files.Select(files.ReadNative).ToArray() };
            return Current;
        }

        private static Tag[] Tags(Candidate release) =>
        [
            new(1, "Night Drive", Artist, release.Album, Artist),
            new(2, release.ReleaseId == ReissueId ? "Full Tide (Reissue Mix)" : "Full Tide", Guest, release.Album, Artist)
        ];
    }

    private sealed record TagFile(Tag Fields, byte[] Audio);

    /// <summary>Independently reads the stored tags and audio bytes at staging, publication and native admission.</summary>
    private sealed class OutputOwner(string fault)
    {
        private readonly Dictionary<string, byte[]> staging = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> discarded = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> published = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> native = new(StringComparer.Ordinal);
        private readonly List<Operation> operations = [];

        internal bool FlacAvailable { get; set; }

        internal Operation[] Operations() => [.. operations];

        internal void Encode(Tag approved, byte[] bytes)
        {
            var observed = fault switch
            {
                "loses-compilation-artist" when approved.Number == 2 => approved with { Artist = Artist },
                "writes-track-artist-as-album-artist" when approved.Number == 2 => approved with { AlbumArtist = Guest },
                _ => approved
            };
            var file = FileName(approved);
            Record(Event.Encode, approved, file);
            staging.Add(file, JsonSerializer.SerializeToUtf8Bytes(new TagFile(observed, bytes)));
        }

        internal ReviewedOutput VerifyStaged(Tag approved, string expectedAudioDigest)
        {
            var file = FileName(approved);
            if (fault != "omits-readback") Record(Event.VerifyFile, approved, file);
            var observed = Read(staging[file], file, FileState.VerifiedStaged);
            return MatchesReviewedOutput(observed, approved, expectedAudioDigest) ? observed : observed with { State = FileState.Rejected };
        }

        internal ReviewedOutput Discard(Tag approved)
        {
            var file = FileName(approved);
            Record(Event.Discard, approved, file);
            var bytes = staging[file];
            staging.Remove(file);
            if (fault == "includes-incomplete") discarded.Add(file, bytes);
            return new(approved, file, "", FileState.DiscardedIncomplete);
        }

        internal ReviewedOutput Publish(ReviewedOutput output)
        {
            Record(Event.Publish, output.Tag, output.File);
            var bytes = staging.TryGetValue(output.File, out var verified) ? verified : discarded[output.File];
            published[output.File] = bytes.ToArray();
            return Read(published[output.File], output.File, FileState.Published);
        }

        internal ReviewedOutput StageImport(ReviewedOutput output)
        {
            Record(Event.StageNativeImport, output.Tag, output.File);
            var file = fault == "offers-unreviewed-file" ? "Track from another job.flac" : output.File;
            return Read(published[output.File], file, FileState.Published);
        }

        internal void Import(ReviewedOutput output)
        {
            Record(Event.Import, output.Tag, output.File);
            var bytes = published.TryGetValue(output.File, out var source) ? source : published[FileName(output.Tag)];
            if (fault == "retags-during-import")
            {
                var decoded = Decode(bytes);
                bytes = JsonSerializer.SerializeToUtf8Bytes(decoded with { Fields = decoded.Fields with { Artist = "Provider updated" } });
            }
            native[output.File] = bytes.ToArray();
        }

        internal ReviewedOutput ReadNative(ReviewedOutput output)
        {
            Record(Event.ReadNative, output.Tag, output.File);
            return Read(native[output.File], output.File, FileState.Imported);
        }

        private static ReviewedOutput Read(byte[] bytes, string path, FileState state)
        {
            var stored = Decode(bytes);
            return new(stored.Fields, path, Digest(stored.Audio), state);
        }

        private static TagFile Decode(byte[] bytes) => JsonSerializer.Deserialize<TagFile>(bytes) ??
            throw new InvalidDataException("No tags are present in the synthetic output.");

        private void Record(Event kind, Tag tag, string file) => operations.Add(new(kind, tag.Number, file));
    }

    private static string Digest(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
}
