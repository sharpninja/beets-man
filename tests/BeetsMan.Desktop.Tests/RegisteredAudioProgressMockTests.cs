using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.RegisteredAudioProgressEvidence;

namespace BeetsMan.Desktop.Tests;

/// <summary>Pins the visible Registered audio progress to the existing metadata and verified audio owners.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and ac-native-pending-track keep metadata and verified audio distinct.</remarks>
public sealed class RegisteredAudioProgressMockTests
{
    [Theory]
    [InlineData("valid", null)]
    [InlineData("metadata disappeared", "metadata remains accepted")]
    [InlineData("false initial progress", "no admitted audio progress")]
    [InlineData("foreign receipt", "exact receipt scope")]
    [InlineData("wrong manifest", "exact receipt scope")]
    [InlineData("duplicate file", "unique file receipts")]
    [InlineData("count unavailable", "only independently verified files")]
    [InlineData("claim unavailable verified", "unavailable file lacks verification")]
    [InlineData("stale after resume", "both files verified after resume")]
    public void SetupReportsOnlyDurableAudioProgress(string variant, string? rejected)
    {
        var scope = new AudioScope(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new('A', 64), new('B', 64));
        var first = new AudioFileObservation(Guid.NewGuid(), scope, new('C', 64), Available: true, DurableVerification: true);
        var second = new AudioFileObservation(Guid.NewGuid(), scope, first.ManifestDigest, Available: false, DurableVerification: false);
        var accepted = new AudioProgressCase(scope, first.ManifestDigest, first.FileId, second.FileId);
        var initial = new AudioPhase(scope, MetadataAccepted: true,
            variant == "false initial progress" ? new AudioCount(first.ManifestDigest, 0, 2) : null, []);
        var interrupted = new AudioPhase(scope, variant != "metadata disappeared",
            new(first.ManifestDigest, variant == "count unavailable" ? 2 : 1, 2),
            variant switch
            {
                "foreign receipt" => [first with { Scope = scope with { DesktopId = Guid.NewGuid() } }, second],
                "wrong manifest" => [first with { ManifestDigest = new('D', 64) }, second],
                "duplicate file" => [first, second with { FileId = first.FileId }],
                "claim unavailable verified" => [first, second with { DurableVerification = true }],
                _ => [first, second]
            });
        var resumed = new AudioPhase(scope, MetadataAccepted: true,
            new(first.ManifestDigest, variant == "stale after resume" ? 1 : 2, 2),
            [first, second with { Available = true, DurableVerification = true }]);

        if (rejected is null)
            AssertProgress(accepted, initial, interrupted, resumed);
        else
            Assert.Contains(rejected, Assert.ThrowsAny<XunitException>(() => AssertProgress(accepted, initial, interrupted, resumed)).Message,
                StringComparison.Ordinal);
    }
}

internal static class RegisteredAudioProgressEvidence
{
    internal sealed record AudioScope(Guid LibraryId, Guid AgreementId, Guid DesktopId, Guid SourceId, Guid SnapshotId, Guid LocalCatalogId,
        string SourceManifestDigest, string MetadataApprovalDigest);

    internal sealed record AudioFileObservation(Guid FileId, AudioScope Scope, string ManifestDigest, bool Available, bool DurableVerification);
    internal sealed record AudioCount(string ManifestDigest, int VerifiedFiles, int ExpectedFiles);
    internal sealed record AudioPhase(AudioScope MetadataScope, bool MetadataAccepted, AudioCount? Audio, AudioFileObservation[] Files);
    internal sealed record AudioProgressCase(AudioScope Scope, string AudioManifestDigest, Guid FirstFile, Guid SecondFile);

    internal static void AssertProgress(AudioProgressCase expected, AudioPhase initial, AudioPhase interrupted, AudioPhase resumed)
    {
        Assert.All(new[] { initial, interrupted, resumed }, phase =>
            Assert.True(phase.MetadataAccepted && phase.MetadataScope == expected.Scope, "Exact metadata remains accepted throughout."));
        Assert.True(initial.Audio is null && initial.Files.Length == 0, "Show no admitted audio progress until an audio manifest is retained.");
        AssertPhase(expected, interrupted);
        Assert.True(interrupted.Audio!.VerifiedFiles == 1, "Count only independently verified files after interruption.");
        Assert.True(interrupted.Files.Single(file => file.FileId == expected.FirstFile).Available &&
            !interrupted.Files.Single(file => file.FileId == expected.SecondFile).Available,
            "Keep the first published file playable while the second remains pending after relaunch.");
        AssertPhase(expected, resumed);
        Assert.True(resumed.Audio!.VerifiedFiles == 2 && resumed.Files.All(file => file.Available), "Show both files verified after resume.");
    }

    private static void AssertPhase(AudioProgressCase expected, AudioPhase phase)
    {
        Assert.True(phase.Audio is { ExpectedFiles: 2 } observed && observed.ManifestDigest == expected.AudioManifestDigest,
            "Show progress for the exact admitted two-file manifest.");
        Assert.True(phase.Files.Select(file => file.FileId).ToHashSet().SetEquals([expected.FirstFile, expected.SecondFile]) &&
            phase.Files.Length == 2, "Count unique file receipts for the exact admitted identities.");
        Assert.All(phase.Files, file =>
        {
            Assert.True(file.Scope == expected.Scope && file.ManifestDigest == expected.AudioManifestDigest, "Check the exact receipt scope.");
            Assert.True(file.Available == file.DurableVerification, "An unavailable file lacks verification and cannot count as published audio.");
        });
        if (phase.Files.Any(file => !file.Available))
            Assert.True(phase.Audio!.VerifiedFiles == phase.Files.Count(file => file.DurableVerification), "Count only independently verified files.");
    }
}
