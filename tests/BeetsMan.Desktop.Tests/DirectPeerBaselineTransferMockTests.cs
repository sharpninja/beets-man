using BeetsMan.Desktop.Application.PeerSync;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerBaselineTransferAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves initial transfer observations against a deterministic source and target before wiring the transport.</summary>
/// <remarks>2026-11-29: Add mock-first coverage of TEST-PEERSYNC-001 source capture, acknowledgment, and large-row preservation.</remarks>
public sealed class DirectPeerBaselineTransferMockTests
{
    /// <summary>Checks a complete transfer driven by two independently admitted local workspaces.</summary>
    [Fact]
    public void SnapshotIsPinnedAndObservedByBothDesktops() => Verify(Observe(), expectedRows: 3, expectedTitle: "Pinned title");

    /// <summary>Verifies that the shared assertions discriminate each rejected transfer observation.</summary>
    [Theory]
    [InlineData("source leaked before selection")]
    [InlineData("recaptured after interruption")]
    [InlineData("included post-capture edit")]
    [InlineData("source never activated")]
    [InlineData("target published another snapshot")]
    [InlineData("bound the wrong local catalog")]
    [InlineData("incomplete catalog")]
    [InlineData("skipped initial origin cursor")]
    [InlineData("receiver finalized without acknowledgment")]
    [InlineData("source trusted a different digest")]
    [InlineData("large playlist truncated")]
    [InlineData("published a private draft")]
    [InlineData("overwrote own catalog")]
    public void IncorrectSnapshotTransferIsRejected(string defect)
    {
        var good = Observe();
        var bad = defect switch
        {
            "source leaked before selection" => good with { WaitingSnapshotId = good.CapturedSnapshot },
            "recaptured after interruption" => good with { ReopenedSnapshot = Guid.Empty },
            "included post-capture edit" => good with { ReopenedTitle = "New title" },
            "source never activated" => good with { SourceActiveSnapshot = null },
            "target published another snapshot" => good with { TargetActiveSnapshot = good.ReceiverCatalog },
            "bound the wrong local catalog" => good with { TargetBinding = good.SourceBinding },
            "incomplete catalog" => good with { VerifiedTargetRows = 2 },
            "skipped initial origin cursor" => good with { TargetSourceCursor = 1 },
            "receiver finalized without acknowledgment" => good with { ReceiverFinalized = false },
            "source trusted a different digest" => good with { SourceSawExactReceipt = false },
            "large playlist truncated" => good with { PreservedLargePlaylist = false },
            "published a private draft" => good with { SourceIncludedPrivateDraft = true },
            "overwrote own catalog" => good with { OwnCatalogPreserved = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(bad, expectedRows: 3, expectedTitle: "Pinned title"));
    }

    private static Observations Observe()
    {
        Guid source = new("6d9824b3-d077-4db1-ae1e-6789dee1bdea");
        Guid receiver = new("6f697b42-57c9-437a-9609-a641d8fe6fdc");
        Guid snapshot = new("5889eda2-d341-44b8-ade3-625a8aea4af5");
        return new(receiver, source, DirectPeerSyncStage.Admitted, null, snapshot, snapshot, "Pinned title", "Pinned title",
            snapshot, snapshot, source, receiver, 3, 0, 0, true, true, true, false, true);
    }
}
