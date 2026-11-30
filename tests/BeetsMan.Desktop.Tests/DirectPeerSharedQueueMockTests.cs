using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerSharedQueueAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises independent queue observations before binding the shared player path.</summary>
/// <remarks>2026-11-30: Cover selection, approval, replay and isolation for TEST-PEERSYNC-001.</remarks>
public sealed class DirectPeerSharedQueueMockTests
{
    [Fact]
    public void RetainsSharedQueueScope() => Verify(Observe());

    [Theory]
    [InlineData("lost order")]
    [InlineData("changed private playlist")]
    [InlineData("published private stage")]
    [InlineData("loaded private backing")]
    [InlineData("missing direct receipt")]
    [InlineData("missing batch stage")]
    [InlineData("missing reviewed receipt")]
    [InlineData("lost restored scope")]
    [InlineData("lost pending save")]
    [InlineData("repeated committed effect")]
    [InlineData("wrote to wrong scope")]
    [InlineData("opened unrelated private audio")]
    public void RejectsIncorrectQueueOutcome(string defect)
    {
        var normal = Observe();
        var wrong = defect switch
        {
            "lost order" => normal with { Published = normal.Original },
            "changed private playlist" => normal with { Private = normal.Published },
            "published private stage" => normal with { RemoteWhileStaged = normal.Original },
            "loaded private backing" => normal with { LoadedShared = false },
            "missing direct receipt" => normal with { DirectReceipt = false },
            "missing batch stage" => normal with { StagedReceipt = false },
            "missing reviewed receipt" => normal with { ReviewedReceipt = false },
            "lost restored scope" => normal with { RestoredScope = false },
            "lost pending save" => normal with { RecoveredSave = false },
            "repeated committed effect" => normal with { ReplayUnchanged = false },
            "wrote to wrong scope" => normal with { IncorrectScope = null },
            "opened unrelated private audio" => normal with { UnavailablePlayback = null },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(wrong));
    }

    private static Observations Observe()
    {
        Guid[] original = [new("3cfac666-30fd-454a-90ca-e0100fd4bce3"), new("6898f26d-33d1-4c4e-89d5-a3cac1aebea6"), new("66502c73-5338-40eb-8f6c-09a008f95d5e")];
        var reverse = original.Reverse().ToArray();
        return new(original, reverse, original, reverse, true, true, true, true, true, true, true,
            "queue-catalog-selection-changed", "shared-media-unavailable");
    }
}
