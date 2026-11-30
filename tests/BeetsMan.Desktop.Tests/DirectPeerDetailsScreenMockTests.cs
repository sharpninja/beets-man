using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Qualifies the screen checks for explicit conflict and audio approval and exact dispatch authority.</summary>
/// <remarks>2026-11-30: Exercise TEST-PEERSYNC-001 before binding the actual detail screens.</remarks>
public sealed class DirectPeerDetailsScreenMockTests
{
    [Theory]
    [InlineData("separate")]
    [InlineData("empty")]
    [InlineData("early catalog")]
    [InlineData("early folder")]
    [InlineData("wrong folder")]
    [InlineData("overwrite private")]
    public void ReceiverChoosesStorageAndApprovedFolder(string scenario)
    {
        var agreement = Guid.NewGuid();
        var primary = Guid.NewGuid();
        var separate = !string.Equals(scenario, "empty", StringComparison.Ordinal);
        var root = new DirectPeerReceivingRoot(Guid.NewGuid(), Path.Combine(Path.GetTempPath(), "receiver"));
        var request = new StartDirectPeerSync(agreement, 5, separate ? Guid.NewGuid() : primary,
            separate ? DirectPeerCatalogChoice.CreateSeparateCatalog : DirectPeerCatalogChoice.UseEmptyCatalog, root.Id);
        var correct = new DirectPeerDetailsScreenAssertions.ReceiverObservation(false, false, request, root.AbsolutePath);
        var observed = scenario switch
        {
            "early catalog" => correct with { StartBeforeChoice = true },
            "early folder" => correct with { StartBeforeFolder = true },
            "wrong folder" => correct with { Started = request with { ReceivingRootId = Guid.NewGuid() } },
            "overwrite private" => correct with { Started = request with { LocalCatalogId = primary } },
            _ => correct
        };
        void Verify() => DirectPeerDetailsScreenAssertions.VerifyReceiver(agreement, primary, root, separate, observed);
        if (scenario is "separate" or "empty")
            Verify();
        else
            Assert.ThrowsAny<XunitException>(Verify);
    }

    [Theory]
    [InlineData("correct")]
    [InlineData("implicit conflict choice")]
    [InlineData("hidden version")]
    [InlineData("old conflict revision")]
    [InlineData("omitted conflict head")]
    [InlineData("wrong conflict choice")]
    [InlineData("immediate audio submission")]
    [InlineData("wrong audio destination")]
    [InlineData("wrong agreement")]
    [InlineData("wrong media version")]
    [InlineData("queued shown as available")]
    [InlineData("available shown as queued")]
    [InlineData("library kept stale availability")]
    public void DetailsUseTheReviewedVersions(string scenario)
    {
        var track = Guid.NewGuid();
        var first = new DirectPeerVersionId(Guid.NewGuid(), Guid.NewGuid());
        var second = new DirectPeerVersionId(Guid.NewGuid(), Guid.NewGuid());
        var conflict = new DirectPeerConflict(new string('C', 64), 2, DirectPeerRecordKinds.Catalog, track,
            [new(first, new(false, [1])), new(second, new(false, [2]))]);
        var media = new DirectPeerAudioTrackReview(Guid.NewGuid(), 4, track, second, Guid.NewGuid());
        var resolution = new ResolveDirectPeerConflict(media.AgreementId, conflict.Id, conflict.Revision, [first, second], new DirectPeerResolution.Keep(second));
        var audio = new RequestDirectPeerAudio(media.AgreementId, media.AgreementRevision, media.TrackId, media.MediaVersion);
        var directory = Path.Combine(Path.GetTempPath(), "approved-music");
        var correct = new DirectPeerDetailsScreenAssertions.Observation(false, "Private edit", "Other desktop edit", resolution,
            false, "Track to sync", directory, audio, "Queued", "Available", true);
        var actual = scenario switch
        {
            "implicit conflict choice" => correct with { ResolveBeforeChoice = true },
            "hidden version" => correct with { FirstVersion = string.Empty },
            "old conflict revision" => correct with { Resolution = resolution with { ExpectedRevision = 1 } },
            "omitted conflict head" => correct with { Resolution = resolution with { ReviewedHeads = [second] } },
            "wrong conflict choice" => correct with { Resolution = resolution with { Resolution = new DirectPeerResolution.Keep(first) } },
            "immediate audio submission" => correct with { AudioDispatchedWithoutReview = true },
            "wrong audio destination" => correct with { Destination = directory + "-wrong" },
            "wrong agreement" => correct with { Audio = audio with { AgreementId = Guid.NewGuid() } },
            "wrong media version" => correct with { Audio = audio with { ReviewedMediaVersion = first } },
            "queued shown as available" => correct with { Queued = "Available" },
            "available shown as queued" => correct with { Finished = "Queued" },
            "library kept stale availability" => correct with { ReturnedTrackAvailable = false },
            _ => correct
        };
        void Check() => DirectPeerDetailsScreenAssertions.Verify(conflict, media, directory, actual);
        if (string.Equals(scenario, "correct", StringComparison.Ordinal))
            Check();
        else
            Assert.ThrowsAny<XunitException>(Check);
    }
}
