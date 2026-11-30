using BeetsMan.Desktop.Application.Dispatch;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Qualifies the catalog scopes required by the ordinary editors and queue.</summary>
/// <remarks>2026-11-30: Exercise TEST-PEERSYNC-001 against FR-PEERSYNC-001#ac-committed-records and FR-PLAYER-001#ac-queue-autosave.</remarks>
public sealed class DirectCatalogEditingMockTests
{
    [Theory]
    [InlineData("correct")]
    [InlineData("unscoped tag read")]
    [InlineData("tag edit sent to private catalog")]
    [InlineData("playlist draft owned by another agreement")]
    [InlineData("playlist edit sent to private catalog")]
    [InlineData("playlist saved in wrong catalog")]
    [InlineData("batch mode loaded from primary")]
    [InlineData("wrong batch authority")]
    [InlineData("commit sent to primary")]
    [InlineData("queue loaded from primary")]
    [InlineData("queue edit followed Library selection")]
    public void OrdinaryEditorCommandsKeepTheirCatalogOwner(string scenario)
    {
        var shared = new DirectPeerCatalogTarget(Guid.NewGuid(), Guid.NewGuid());
        var other = new DirectPeerCatalogTarget(Guid.NewGuid(), Guid.NewGuid());
        var correct = new DirectCatalogEditingAssertions.Observation(shared, shared, shared, shared, shared,
            shared, shared.AgreementId, shared, shared, shared);
        var observed = scenario switch
        {
            "unscoped tag read" => correct with { ReadTags = null },
            "tag edit sent to private catalog" => correct with { SaveTags = null },
            "playlist draft owned by another agreement" => correct with { NewDraft = other },
            "playlist edit sent to private catalog" => correct with { EditDraft = null },
            "playlist saved in wrong catalog" => correct with { SavePlaylist = other },
            "batch mode loaded from primary" => correct with { ReadBatchMode = null },
            "wrong batch authority" => correct with { ProjectedBatch = shared.LocalCatalogId },
            "commit sent to primary" => correct with { CommitBatch = null },
            "queue loaded from primary" => correct with { LoadPlaylistQueue = null },
            "queue edit followed Library selection" => correct with { EditLoadedQueueAfterSelection = other },
            _ => correct
        };
        void VerifyEditing() => DirectCatalogEditingAssertions.Verify(shared, observed);
        if (string.Equals(scenario, "correct", StringComparison.Ordinal))
            VerifyEditing();
        else
            Assert.ThrowsAny<XunitException>(VerifyEditing);
    }
}

/// <summary>Checks that each ordinary command reaches the intended catalog.</summary>
/// <remarks>2026-11-30: Use identical assertions for the mock gate and real bindings for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal static class DirectCatalogEditingAssertions
{
    internal sealed record Observation(DirectPeerCatalogTarget? ReadTags, DirectPeerCatalogTarget? SaveTags,
        DirectPeerCatalogTarget? NewDraft, DirectPeerCatalogTarget? EditDraft, DirectPeerCatalogTarget? SavePlaylist,
        DirectPeerCatalogTarget? ReadBatchMode, Guid? ProjectedBatch, DirectPeerCatalogTarget? CommitBatch,
        DirectPeerCatalogTarget? LoadPlaylistQueue, DirectPeerCatalogTarget? EditLoadedQueueAfterSelection);

    internal static void Verify(DirectPeerCatalogTarget shared, Observation actual)
    {
        Assert.Equal(shared, actual.ReadTags);
        Assert.Equal(shared, actual.SaveTags);
        Assert.Equal(shared, actual.NewDraft);
        Assert.Equal(shared, actual.EditDraft);
        Assert.Equal(shared, actual.SavePlaylist);
        Assert.Equal(shared, actual.ReadBatchMode);
        Assert.Equal(shared.AgreementId, actual.ProjectedBatch);
        Assert.Equal(shared, actual.CommitBatch);
        Assert.Equal(shared, actual.LoadPlaylistQueue);
        Assert.Equal(shared, actual.EditLoadedQueueAfterSelection);
    }
}
