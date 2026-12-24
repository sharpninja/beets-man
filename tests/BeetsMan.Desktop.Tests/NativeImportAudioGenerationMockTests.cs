using BeetsMan.Desktop.Application.Library;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeImportReplicaMediaAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves receiving playback and conflict observations against the exact new file generation.</summary>
/// <remarks>2026-12-13: TEST-LIBRARYREPLICA-001#ac-mock-then-bind independently rejects old receipts and unrelated local files.</remarks>
public sealed class NativeImportAudioGenerationMockTests
{
    private static readonly string Previous = new('D', 64);
    private static readonly string Accepted = new('E', 64);
    private static readonly string Competing = new('F', 64);

    /// <summary>Keeps an origin's already verified audio usable and a receiver's predecessor pending until verified.</summary>
    [Theory]
    [InlineData("local-author", TrackAvailability.Downloaded)]
    [InlineData("prior-receipt", TrackAvailability.Pending)]
    [InlineData("unattributed-same-bytes", TrackAvailability.Pending)]
    [InlineData("new-receipt", TrackAvailability.Downloaded)]
    [InlineData("unrelated-resident", TrackAvailability.Unavailable)]
    [InlineData("stale-agreement", TrackAvailability.Pending)]
    public void ExposesOnlyTheSelectedVerifiedGeneration(string scenario, TrackAvailability expected) =>
        VerifyReceipt(expected, ScriptedObservation(scenario), Accepted, "Music/Orbit.flac", 343);

    /// <summary>Rejects drop of expected availability, operation ownership, content length, path or exact hash.</summary>
    [Theory]
    [InlineData("wrong-state")]
    [InlineData("wrong-length")]
    [InlineData("wrong-path")]
    [InlineData("prior-receipt")]
    [InlineData("foreign-owner")]
    [InlineData("unverified")]
    public void RejectsPlaybackFromUnverifiedResident(string fault)
    {
        var current = ScriptedObservation("new-receipt");
        var bad = fault switch
        {
            "wrong-state" => current with { Availability = TrackAvailability.Pending },
            "wrong-length" => current with { VerifiedLength = 342 },
            "wrong-path" => current with { VerifiedPath = "Private/Orbit.flac" },
            "prior-receipt" => current with { VerifiedHash = Previous },
            "foreign-owner" => current with { ScopedReceipt = false },
            "unverified" => current with { VerifiedHash = null },
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        Assert.ThrowsAny<XunitException>(() => VerifyReceipt(TrackAvailability.Downloaded, bad, Accepted, "Music/Orbit.flac", 343));
    }

    /// <summary>Counts current paths when an import adds a file or replaces an already counted baseline file.</summary>
    [Theory]
    [InlineData(true, false, 0, 2)]
    [InlineData(true, true, 1, 2)]
    [InlineData(false, false, 1, 3)]
    [InlineData(false, true, 2, 3)]
    public void CurrentAudioProgressCountsEachPathOnce(bool replaces, bool available, int ready, int total)
    {
        var active = new Dictionary<string, bool>(StringComparer.Ordinal) { ["Music/Orbit.flac"] = true, ["Music/Basis.flac"] = false };
        active[replaces ? "Music/Orbit.flac" : "Music/Other.flac"] = available;
        VerifyProgress(ready, total, active.Values.Count(value => value), active.Count);
    }

    /// <summary>Rejects counting the old receipt or counting two editions at its same physical path.</summary>
    [Theory]
    [InlineData(1, 2)]
    [InlineData(1, 3)]
    [InlineData(0, 3)]
    public void RejectsCountingSupersededAudio(int available, int total) =>
        Assert.ThrowsAny<XunitException>(() => VerifyProgress(0, 2, available, total));

    /// <summary>Keeps standalone files with the local catalog resolver and checks enrolled playback separately.</summary>
    [Theory]
    [InlineData(true, TrackAvailability.Pending)]
    [InlineData(true, TrackAvailability.Downloaded)]
    [InlineData(false, null)]
    public void RegisteredPlaybackRequiresAnEnrolledCatalog(bool enrolled, TrackAvailability? scoped) =>
        VerifyRegisteredSelection(enrolled, scoped);

    /// <summary>Rejects applying the peer receipt rule to a standalone imported file.</summary>
    [Fact]
    public void StandaloneDoesNotAdoptARegisteredAvailabilityFence() =>
        Assert.ThrowsAny<XunitException>(() => VerifyRegisteredSelection(false, TrackAvailability.Downloaded));

    private static Receipt ScriptedObservation(string scenario) => scenario switch
    {
        "local-author" or "new-receipt" => new(TrackAvailability.Downloaded, true, "Music/Orbit.flac", 343, Accepted, null),
        "prior-receipt" => new(TrackAvailability.Pending, false, null, null, null, Previous),
        "unrelated-resident" => new(TrackAvailability.Unavailable, false, null, null, null, Competing),
        _ => new(TrackAvailability.Pending, false, null, null, null, null)
    };
}
