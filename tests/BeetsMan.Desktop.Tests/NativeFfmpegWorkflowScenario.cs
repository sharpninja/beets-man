using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using static BeetsMan.Testing.NativeFfmpegWorkerEvidence;

namespace BeetsMan.Testing;

internal enum NativeMediaMode { AudioTranscode, VideoExtraction }
internal enum NativeMediaEncoding { Encode, Copy }
internal enum NativeMediaKind { Audio, Video, Subtitle }
internal enum NativeMediaIssue
{
    None, MissingTool, MissingEncoder, UnsupportedCombination, UnsupportedQuality, StreamUnavailable,
    IncompatibleCopy, RuntimeChanged, OutputUnverified, ImportDisabled, WorkerFailed, WorkerInterrupted
}
internal enum NativeMediaActivity { InspectRuntime, ReadSource, Encode, VerifyStagedOutput, Publish, ReviewImport, CommitImport }

internal sealed record NativeMediaTool(string Executable, string Version, string Fingerprint);
internal sealed record NativeMediaFormat(string Container, string Encoder, string Codec, string Quality, int Minimum, int Maximum);
internal sealed record NativeMediaCopyRule(string Container, string Codec);
internal sealed record NativeMediaCapabilities(NativeMediaTool Tool, ImmutableArray<NativeMediaFormat> Formats, ImmutableArray<NativeMediaCopyRule> CopyRules);
internal sealed record NativeMediaStream(int Index, NativeMediaKind Kind, string Codec, int Channels, string Language, string PayloadDigest);
internal sealed record NativeMediaTags(string Title, string Artist, string Album, string AlbumArtist, int Track);
internal sealed record NativeMediaSource(string Path, string FileDigest, NativeMediaTags Tags, ImmutableArray<NativeMediaStream> Streams);
internal sealed record NativeMediaDraft(NativeMediaMode Mode, string Source, int Stream, string Destination, string Container,
    NativeMediaEncoding Encoding, string? Encoder, string? Quality, int? QualityValue, bool? ImportToLibrary = null);
internal sealed record NativeMediaReview(Guid Id, NativeMediaDraft Draft, NativeMediaTool? Tool, NativeMediaStream? Stream,
    bool CanCopy, bool ImportToLibrary, NativeMediaIssue Issue, string? Recovery);
internal sealed record NativeMediaOutput(string Path, string Container, NativeMediaStream Audio, NativeMediaTags Tags, string FileDigest,
    ImmutableArray<NativeMediaStream> AdditionalStreams);
internal sealed record NativeMediaJobResult(NativeMediaIssue Issue, NativeMediaOutput? Output, bool CanContinueToImport, string? Recovery);
internal sealed record NativeMediaHandoff(NativeMediaIssue Issue, Guid? ReviewId, NativeMediaOutput? Output);
internal sealed record NativeMediaCatalog(long Version, ImmutableArray<NativeMediaOutput> Contents);
internal sealed record NativeMediaCall(NativeMediaActivity Activity, string Path, NativeMediaTool? Tool = null, NativeMediaDraft? Draft = null,
    string? ArtifactDigest = null, NativeMediaInputMap? InputMap = null);

/// <summary>Runs the same observed FFmpeg and native import scenarios against either a test port or a product binding.</summary>
/// <remarks>2026-12-12: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and ac-convert-extract, use case 20031.</remarks>
internal interface INativeFfmpegWorkflowScenario
{
    Task SelectRuntimeAsync(string executable);
    Task<NativeMediaCapabilities?> InspectAsync();
    Task ReplaceRuntimeAsync();
    Task RemoveStreamAsync(string source, int stream);
    Task<NativeMediaReview> ReviewAsync(NativeMediaDraft draft);
    Task<NativeMediaJobResult> RunAsync(Guid reviewId);
    Task<NativeMediaHandoff> OpenImportReviewAsync(Guid mediaReviewId);
    Task CommitImportAsync(Guid importReviewId);
    Task<NativeMediaSource> ReadSourceAsync(string path);
    Task<NativeMediaOutput?> FindPublishedAsync(string path);
    Task<NativeDecodedAudio?> ReadDecodedAudioAsync(string path);
    Task<NativeMediaCatalog> ReadCatalogAsync();
    ImmutableArray<NativeMediaCall> Calls { get; }
    ImmutableArray<NativeMediaWorkerObservation> WorkerObservations { get; }
}

/// <summary>Identifies the real coordinator's private, job-scoped source directory.</summary>
internal interface INativeFfmpegPrivateInput
{
    string PrivateSourceDirectory { get; }
}

internal static class NativeFfmpegWorkflowScenario
{
    internal const string PrimaryTool = "/fixtures/ffmpeg/current/ffmpeg";
    internal const string LimitedTool = "/fixtures/ffmpeg/limited/ffmpeg";
    internal const string MissingTool = "/fixtures/ffmpeg/unavailable/ffmpeg";
    internal const string AudioSource = "Sources/Night Drive.wav";
    internal const string AudioDestination = "Intake/Night Drive.flac";
    internal const string VideoSource = "Sources/Open Water session.mkv";
    internal const string VideoDestination = "Intake/Open Water session.m4a";
    internal const int EnglishAudio = 2;
    internal const int FrenchAudio = 1;
    internal const int CommentaryAudio = 4;

    internal static readonly NativeMediaTool Full = new(PrimaryTool, "7.1.1-fixture", Hash("primary-native-executable-v1"));
    internal static readonly NativeMediaTool Limited = new(LimitedTool, "6.1.2-fixture", Hash("limited-native-executable"));
    internal static readonly NativeMediaTool Replaced = new(PrimaryTool, Full.Version, Hash("primary-native-executable-v2"));
    internal static readonly NativeMediaFormat Flac = new("flac", "flac", "flac", "compression", 0, 12);
    internal static readonly NativeMediaFormat Aac = new("m4a", "aac", "aac", "bitrate-kbps", 64, 320);
    internal static readonly NativeMediaFormat LimitedAac = new("m4a", "aac", "aac", "bitrate-kbps", 96, 192);
    internal static readonly NativeMediaCopyRule CopyAac = new("m4a", "aac");
    internal static readonly NativeMediaTags Tags = new("Night Drive", "Aster and the Coast", "Open Water", "Various Artists", 1);
    internal static readonly NativeMediaStream Wave = Stream(0, NativeMediaKind.Audio, "pcm_s16le", 2, "eng", "wave-payload");
    internal static readonly NativeMediaStream English = Stream(EnglishAudio, NativeMediaKind.Audio, "aac", 2, "eng", "mkv-english-payload");
    internal static readonly NativeMediaStream French = Stream(FrenchAudio, NativeMediaKind.Audio, "opus", 6, "fra", "mkv-french-payload");
    internal static readonly NativeMediaStream Commentary = Stream(CommentaryAudio, NativeMediaKind.Audio, "aac", 2, "eng", "mkv-english-commentary-payload");
    internal static readonly NativeMediaSource WaveSource = new(AudioSource, Hash("wave-container-bytes"), Tags, [Wave]);
    internal static readonly NativeMediaSource MovieSource = new(VideoSource, Hash("mkv-container-bytes"), Tags,
        [Stream(0, NativeMediaKind.Video, "h264", 0, "und", "mkv-video-payload"), French, English,
            Stream(3, NativeMediaKind.Subtitle, "subrip", 0, "eng", "mkv-subtitle-payload"), Commentary]);

    internal static NativeMediaDraft AudioDraft() => new(NativeMediaMode.AudioTranscode, AudioSource, 0, AudioDestination,
        "flac", NativeMediaEncoding.Encode, "flac", "compression", 5);

    internal static NativeMediaDraft VideoDraft(bool? import = null) => new(NativeMediaMode.VideoExtraction, VideoSource, EnglishAudio,
        VideoDestination, "m4a", NativeMediaEncoding.Copy, null, null, null, import);

    internal static async Task MediaCapabilitiesFollowInspectedRuntime(INativeFfmpegWorkflowScenario owner)
    {
        await owner.SelectRuntimeAsync(PrimaryTool);
        VerifyCapabilities(Assert.IsType<NativeMediaCapabilities>(await owner.InspectAsync()), Full, [Flac, Aac], [CopyAac]);
        await owner.SelectRuntimeAsync(LimitedTool);
        VerifyCapabilities(Assert.IsType<NativeMediaCapabilities>(await owner.InspectAsync()), Limited, [LimitedAac], [CopyAac]);
        Assert.Equal(new[] { PrimaryTool, LimitedTool }, owner.Calls.Where(call => call.Activity == NativeMediaActivity.InspectRuntime).Select(call => call.Path));
        Assert.DoesNotContain(owner.Calls, call => call.Activity == NativeMediaActivity.Encode);
    }

    internal static async Task MediaCapabilitiesRejectInvalidSettings(INativeFfmpegWorkflowScenario owner, string executable, NativeMediaDraft draft,
        NativeMediaIssue issue, string diagnosticTerm)
    {
        await owner.SelectRuntimeAsync(executable);
        var before = await owner.ReadCatalogAsync();
        var source = await owner.ReadSourceAsync(draft.Source);
        var review = await owner.ReviewAsync(draft);
        VerifyProblem(review.Issue, review.Recovery, issue, diagnosticTerm);
        var result = await owner.RunAsync(review.Id);
        VerifyProblem(result.Issue, result.Recovery, issue, diagnosticTerm);
        Assert.Null(result.Output);
        Assert.False(result.CanContinueToImport);
        await VerifyNoPublishedEffects(owner, draft, source, before, shouldStart: false);
    }

    internal static async Task ReplacedExecutableInvalidatesReviewedSettings(INativeFfmpegWorkflowScenario owner)
    {
        await owner.SelectRuntimeAsync(PrimaryTool);
        var draft = AudioDraft();
        var before = await owner.ReadCatalogAsync();
        var review = await owner.ReviewAsync(draft);
        VerifyReady(review, draft, Wave, false, false);
        await owner.ReplaceRuntimeAsync();
        var result = await owner.RunAsync(review.Id);
        VerifyProblem(result.Issue, result.Recovery, NativeMediaIssue.RuntimeChanged, "executable");
        Assert.Contains(owner.Calls, call => call.Activity == NativeMediaActivity.InspectRuntime && call.Tool == Replaced);
        await VerifyNoPublishedEffects(owner, draft, WaveSource, before, shouldStart: false);
    }

    internal static async Task TranscodeAndExtractPreservingSourceAndTags(INativeFfmpegWorkflowScenario owner,
        NativeMediaDraft draft, NativeMediaSource source, NativeMediaStream chosen, bool canCopy, bool shouldImport,
        NativeMediaTool? runtime = null, int? expectedTone = null)
    {
        var (review, published, catalog) = await VerifyConvertedOutputAsync(owner, draft, source, chosen, canCopy, shouldImport,
            runtime, expectedTone);
        if (draft.Mode == NativeMediaMode.VideoExtraction)
            await VerifyBeetsHandoff(owner, review.Id, published, catalog, shouldImport);
    }

    internal static async Task<(NativeMediaReview Review, NativeMediaOutput Output, NativeMediaCatalog Catalog)> VerifyConvertedOutputAsync(
        INativeFfmpegWorkflowScenario owner, NativeMediaDraft draft, NativeMediaSource source, NativeMediaStream chosen, bool canCopy,
        bool shouldImport, NativeMediaTool? runtime = null, int? expectedTone = null)
    {
        runtime ??= Full;
        await owner.SelectRuntimeAsync(runtime.Executable);
        var catalog = await owner.ReadCatalogAsync();
        var review = await owner.ReviewAsync(draft);
        VerifyReady(review, draft, chosen, canCopy, shouldImport, runtime);
        var result = await owner.RunAsync(review.Id);
        Assert.Equal(NativeMediaIssue.None, result.Issue);
        Assert.Equal(shouldImport, result.CanContinueToImport);
        var published = Assert.IsType<NativeMediaOutput>(await owner.FindPublishedAsync(draft.Destination));
        Assert.Equal(published, result.Output);
        VerifyOutput(published, draft, source, chosen);
        VerifySource(source, await owner.ReadSourceAsync(source.Path));
        VerifyCatalog(catalog, await owner.ReadCatalogAsync());
        var stage = VerifyPipeline(owner, review.Id, draft, runtime, published.FileDigest, source, chosen);
        if (draft.Encoding == NativeMediaEncoding.Encode)
        {
            var tone = expectedTone ?? ExpectedFixtureTone(chosen);
            Assert.True(MatchesDecodedSignal(await owner.ReadDecodedAudioAsync(stage), tone),
                "the verified staged audio contains the selected source signal");
            Assert.True(MatchesDecodedSignal(await owner.ReadDecodedAudioAsync(published.Path), tone),
                "the published encoded audio contains the selected source signal");
        }
        Assert.DoesNotContain(owner.Calls, IsImport);
        return (review, published, catalog);
    }

    internal static async Task IncompatibleCopyOffersExplicitFallback(INativeFfmpegWorkflowScenario owner)
    {
        await owner.SelectRuntimeAsync(PrimaryTool);
        var copy = VideoDraft(import: false) with { Stream = FrenchAudio };
        var catalog = await owner.ReadCatalogAsync();
        var review = await owner.ReviewAsync(copy);
        Assert.Equal(French, review.Stream);
        Assert.False(review.CanCopy);
        VerifyProblem(review.Issue, review.Recovery, NativeMediaIssue.IncompatibleCopy, "aac");
        var rejected = await owner.RunAsync(review.Id);
        VerifyProblem(rejected.Issue, rejected.Recovery, NativeMediaIssue.IncompatibleCopy, "aac");
        Assert.Null(rejected.Output);
        await VerifyNoPublishedEffects(owner, copy, MovieSource, catalog, shouldStart: false);

        var encode = copy with { Encoding = NativeMediaEncoding.Encode, Encoder = "aac", Quality = "bitrate-kbps", QualityValue = 192 };
        await TranscodeAndExtractPreservingSourceAndTags(owner, encode, MovieSource, French, canCopy: false, shouldImport: false);
    }

    internal static async Task VanishedVideoStreamStopsReviewedJob(INativeFfmpegWorkflowScenario owner)
    {
        await owner.SelectRuntimeAsync(PrimaryTool);
        var draft = VideoDraft();
        var catalog = await owner.ReadCatalogAsync();
        var review = await owner.ReviewAsync(draft);
        VerifyReady(review, draft, English, true, true);
        await owner.RemoveStreamAsync(VideoSource, EnglishAudio);
        var outsideChange = await owner.ReadSourceAsync(VideoSource);
        Assert.DoesNotContain(outsideChange.Streams, stream => stream.Index == EnglishAudio);
        Assert.Contains(French, outsideChange.Streams);
        Assert.Contains(Commentary, outsideChange.Streams);
        var outcome = await owner.RunAsync(review.Id);
        VerifyProblem(outcome.Issue, outcome.Recovery, NativeMediaIssue.StreamUnavailable, "stream 2");
        await VerifyNoPublishedEffects(owner, draft, outsideChange, catalog, shouldStart: false);
    }

    internal static async Task UnverifiedStagedMediaCannotPublishOrImport(INativeFfmpegWorkflowScenario owner)
    {
        await owner.SelectRuntimeAsync(PrimaryTool);
        var draft = VideoDraft();
        var catalog = await owner.ReadCatalogAsync();
        var review = await owner.ReviewAsync(draft);
        VerifyReady(review, draft, English, true, true);
        var outcome = await owner.RunAsync(review.Id);
        VerifyProblem(outcome.Issue, outcome.Recovery, NativeMediaIssue.OutputUnverified, "output");
        Assert.Null(outcome.Output);
        Assert.False(outcome.CanContinueToImport);
        await VerifyNoPublishedEffects(owner, draft, MovieSource, catalog, shouldStart: true);
        Assert.Single(owner.Calls, call => call.Activity == NativeMediaActivity.VerifyStagedOutput);
        Assert.Null((await owner.OpenImportReviewAsync(review.Id)).ReviewId);
        Assert.DoesNotContain(owner.Calls, IsImport);
    }

    private static void VerifyCapabilities(NativeMediaCapabilities capabilities, NativeMediaTool tool,
        ImmutableArray<NativeMediaFormat> expectedFormats, ImmutableArray<NativeMediaCopyRule> expectedCopies)
    {
        Assert.Equal(tool, capabilities.Tool);
        Assert.True(expectedFormats.SequenceEqual(capabilities.Formats), "formats and quality ranges come from the selected executable");
        Assert.Equal(expectedCopies, capabilities.CopyRules.AsEnumerable());
    }

    private static void VerifyReady(NativeMediaReview review, NativeMediaDraft draft, NativeMediaStream stream, bool canCopy, bool import,
        NativeMediaTool? runtime = null)
    {
        Assert.Equal(NativeMediaIssue.None, review.Issue);
        Assert.NotEqual(Guid.Empty, review.Id);
        Assert.Equal(runtime ?? Full, review.Tool);
        Assert.Equal(draft, review.Draft);
        Assert.True(stream == review.Stream, "review pins the exact selected input stream");
        Assert.Equal(canCopy, review.CanCopy);
        Assert.True(import == review.ImportToLibrary, "extraction defaults to regular import and preserves an explicit opt-out");
    }

    private static void VerifyOutput(NativeMediaOutput output, NativeMediaDraft draft, NativeMediaSource source, NativeMediaStream stream)
    {
        Assert.Equal(draft.Destination, output.Path);
        Assert.Equal(draft.Container, output.Container);
        Assert.Empty(output.AdditionalStreams);
        Assert.Equal((NativeMediaKind.Audio, stream.Channels, stream.Language), (output.Audio.Kind, output.Audio.Channels, output.Audio.Language));
        Assert.Equal(draft.Encoding == NativeMediaEncoding.Copy ? stream.Codec : draft.Encoder, output.Audio.Codec);
        if (draft.Encoding == NativeMediaEncoding.Copy)
            Assert.True(stream.PayloadDigest == output.Audio.PayloadDigest, "compatible stream copy retains exact encoded payload bytes");
        Assert.True(source.Tags == output.Tags, "the verified output retains every supported tag including album artist and track number");
        Assert.NotEqual(source.FileDigest, output.FileDigest);
        Assert.Matches("^[A-F0-9]{64}$", output.FileDigest);
    }

    private static string VerifyPipeline(INativeFfmpegWorkflowScenario owner, Guid review, NativeMediaDraft draft, NativeMediaTool runtime, string digest,
        NativeMediaSource source, NativeMediaStream chosen)
    {
        var calls = owner.Calls.Where(call => call.Activity is NativeMediaActivity.Encode or NativeMediaActivity.VerifyStagedOutput or NativeMediaActivity.Publish).ToArray();
        Assert.True(calls.Select(call => call.Activity).SequenceEqual([NativeMediaActivity.Encode, NativeMediaActivity.VerifyStagedOutput, NativeMediaActivity.Publish]),
            "independent staged readback must finish before publication");
        Assert.Equal((runtime, draft), (calls[0].Tool, calls[0].Draft));
        var expectedMap = ToInputMap(source, chosen);
        if (owner is INativeFfmpegPrivateInput binding)
        {
            var privatePath = calls[0].Path;
            Assert.Equal(binding.PrivateSourceDirectory, Path.GetDirectoryName(privatePath));
            Assert.StartsWith(review.ToString("N") + "-", Path.GetFileName(privatePath), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Path.GetExtension(draft.Source), Path.GetExtension(privatePath));
            expectedMap = expectedMap with { SourcePath = privatePath };
        }
        else
        {
            Assert.Equal(draft.Source, calls[0].Path);
        }
        Assert.True(calls[0].InputMap == expectedMap, "the actual worker map contains the reviewed source and exact stream");
        Assert.NotEqual(draft.Destination, calls[1].Path);
        Assert.NotEqual(draft.Source, calls[1].Path);
        Assert.Contains(review.ToString("N"), calls[1].Path, StringComparison.OrdinalIgnoreCase);
        Assert.True(digest == calls[1].ArtifactDigest && digest == calls[2].ArtifactDigest,
            "the published file must have the exact verified staged bytes");
        Assert.Equal(draft.Destination, calls[2].Path);
        return calls[1].Path;
    }

    private static async Task VerifyBeetsHandoff(INativeFfmpegWorkflowScenario owner, Guid reviewId, NativeMediaOutput output,
        NativeMediaCatalog catalog, bool shouldImport)
    {
        var handoff = await owner.OpenImportReviewAsync(reviewId);
        if (!shouldImport)
        {
            Assert.Equal(NativeMediaIssue.ImportDisabled, handoff.Issue);
            Assert.Null(handoff.ReviewId);
            Assert.DoesNotContain(owner.Calls, IsImport);
            VerifyCatalog(catalog, await owner.ReadCatalogAsync());
            return;
        }

        Assert.Equal(NativeMediaIssue.None, handoff.Issue);
        Assert.Equal(output, handoff.Output);
        var importReview = Assert.IsType<Guid>(handoff.ReviewId);
        Assert.NotEqual(Guid.Empty, importReview);
        VerifyCatalog(catalog, await owner.ReadCatalogAsync());
        await owner.CommitImportAsync(importReview);
        Assert.Collection(owner.Calls.Where(IsImport),
            call => Assert.Equal((NativeMediaActivity.ReviewImport, output.Path), (call.Activity, call.Path)),
            call => Assert.Equal((NativeMediaActivity.CommitImport, output.Path), (call.Activity, call.Path)));
        VerifyCatalog(new(catalog.Version + 1, catalog.Contents.Add(output)), await owner.ReadCatalogAsync());
    }

    internal static async Task VerifyNoPublishedEffects(INativeFfmpegWorkflowScenario owner, NativeMediaDraft draft, NativeMediaSource source,
        NativeMediaCatalog catalog, bool shouldStart)
    {
        Assert.True((shouldStart ? 1 : 0) == owner.Calls.Count(call => call.Activity == NativeMediaActivity.Encode),
            "preflight and output verification must observe the exact number of encoder starts");
        Assert.DoesNotContain(owner.Calls, call => call.Activity == NativeMediaActivity.Publish || IsImport(call));
        Assert.Null(await owner.FindPublishedAsync(draft.Destination));
        VerifySource(source, await owner.ReadSourceAsync(draft.Source));
        VerifyCatalog(catalog, await owner.ReadCatalogAsync());
    }

    private static void VerifyProblem(NativeMediaIssue issue, string? recovery, NativeMediaIssue expected, string diagnosticTerm)
    {
        Assert.Equal(expected, issue);
        Assert.Contains(diagnosticTerm, Assert.IsType<string>(recovery), StringComparison.OrdinalIgnoreCase);
    }

    internal static void VerifySource(NativeMediaSource expected, NativeMediaSource actual)
    {
        Assert.True(expected.FileDigest == actual.FileDigest, "source file bytes remain identical");
        Assert.Equal((expected.Path, expected.Tags), (actual.Path, actual.Tags));
        Assert.True(expected.Streams.SequenceEqual(actual.Streams), "all source streams are preserved");
    }

    internal static void VerifyCatalog(NativeMediaCatalog expected, NativeMediaCatalog actual) =>
        Assert.True(expected.Version == actual.Version && expected.Contents.SequenceEqual(actual.Contents),
            "native catalog changes only after the exact regular beets import review is accepted");

    private static bool IsImport(NativeMediaCall call) =>
        call.Activity is NativeMediaActivity.ReviewImport or NativeMediaActivity.CommitImport;

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static NativeMediaStream Stream(int index, NativeMediaKind kind, string codec, int channels, string language, string payload) =>
        new(index, kind, codec, channels, language, Hash(payload));
}
