using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerSharedPlaybackAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the shared playback assertions against controlled backend and repository observations.</summary>
/// <remarks>2026-11-30: Exercise TEST-PEERSYNC-001 and TEST-PLAYER-001 before binding to the production transport.</remarks>
public sealed class DirectPeerSharedPlaybackMockTests
{
    private const string Media = "/catalog/Music/shared.flac";
    private static readonly Guid Started = new("728e8fe8-2337-4483-8e5b-804eca57dc67");
    private static readonly Guid Next = new("b3cd29b8-d66a-4c1d-bf45-5f80d8d16879");

    [Fact]
    public void SharedPlaybackRecordsEachOccurrenceOnce() => Verify(Fake(), Media, Started, Next);

    /// <summary>Accepts a complete fence and rejects each omitted deck control or backend side effect.</summary>
    /// <remarks>2026-11-30: Prove the deck isolation assertions before implementation for TEST-PEERSYNC-001.</remarks>
    [Fact]
    public void ScopedDeckControlsRejectWrongOwnerBeforeChangingAudio()
    {
        const string fence = "deck-catalog-selection-changed";
        var observed = new DeckObservation(fence, fence, fence, fence, 0);
        VerifyDeckFence(observed);
        foreach (var wrong in new[] { observed with { Seek = null }, observed with { ExplicitPlay = null },
            observed with { Pause = null }, observed with { Stop = null }, observed with { PrivateDeckChanges = 1 } })
            Assert.ThrowsAny<XunitException>(() => VerifyDeckFence(wrong));
    }

    [Theory]
    [InlineData("wrong file")]
    [InlineData("lost checkpoint position")]
    [InlineData("duplicate history on resume")]
    [InlineData("private history changed")]
    [InlineData("history did not sync")]
    [InlineData("checkpoint not coupled")]
    [InlineData("missing media not reported")]
    [InlineData("private fallback prepared")]
    public void RejectsIncorrectPlaybackObservation(string defect)
    {
        var observed = Fake();
        var wrong = defect switch
        {
            "wrong file" => observed with { PreparedPaths = [Media, "/private/same-id.flac", Media] },
            "lost checkpoint position" => observed with { Positions = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero] },
            "duplicate history on resume" => observed with { SharedPlays = [Started, Started, Next] },
            "private history changed" => observed with { PrivatePlays = [Started] },
            "history did not sync" => observed with { PeerPlays = [Started] },
            "checkpoint not coupled" => observed with { CheckpointPlay = Started },
            "missing media not reported" => observed with { MissingMedia = null },
            "private fallback prepared" => observed with { MissingMediaPrepares = 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(wrong, Media, Started, Next));
    }

    private static Observation Fake() => new([Media, Media, Media], [TimeSpan.Zero, TimeSpan.FromSeconds(13), TimeSpan.Zero],
        [Started, Next], [], [Started, Next], Next, "shared-media-unavailable", 0);
}
