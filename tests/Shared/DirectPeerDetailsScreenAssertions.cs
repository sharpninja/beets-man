using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks exact reviewed version choices and visible audio transfer state.</summary>
/// <remarks>2026-11-30: Cover FR-PEERSYNC-001#ac-committed-records and ac-missing-audio with the same screen assertions before and after binding.</remarks>
internal static class DirectPeerDetailsScreenAssertions
{
    internal sealed record Observation(bool ResolveBeforeChoice, string? FirstVersion, string? SecondVersion,
        ResolveDirectPeerConflict? Resolution, bool AudioDispatchedWithoutReview, string? Track, string? Destination,
        RequestDirectPeerAudio? Audio, string? Queued, string? Finished, bool ReturnedTrackAvailable);

    internal sealed record ReceiverObservation(bool StartBeforeChoice, bool StartBeforeFolder, StartDirectPeerSync? Started, string? Folder);

    internal static void Verify(DirectPeerConflict conflict, DirectPeerAudioTrackReview media, string directory, Observation observed)
    {
        Assert.False(observed.ResolveBeforeChoice);
        Assert.Contains("Private edit", observed.FirstVersion, StringComparison.Ordinal);
        Assert.Contains("Other desktop edit", observed.SecondVersion, StringComparison.Ordinal);
        var resolution = Assert.IsType<ResolveDirectPeerConflict>(observed.Resolution);
        Assert.Equal(media.AgreementId, resolution.AgreementId);
        Assert.Equal(conflict.Id, resolution.ConflictId);
        Assert.Equal(conflict.Revision, resolution.ExpectedRevision);
        Assert.Equal(conflict.Heads.Select(head => head.Id), resolution.ReviewedHeads);
        Assert.Equal(new DirectPeerResolution.Keep(conflict.Heads[1].Id), resolution.Resolution);
        Assert.False(observed.AudioDispatchedWithoutReview);
        Assert.Equal("Track to sync", observed.Track);
        Assert.Equal(directory, observed.Destination);
        Assert.Equal(new RequestDirectPeerAudio(media.AgreementId, media.AgreementRevision, media.TrackId, media.MediaVersion), observed.Audio);
        Assert.Contains("Queued", observed.Queued, StringComparison.Ordinal);
        Assert.Contains("Available", observed.Finished, StringComparison.Ordinal);
        Assert.True(observed.ReturnedTrackAvailable);
    }

    /// <summary>Checks both receiving storage choices under the explicit audio folder requirement.</summary>
    /// <remarks>2026-11-30: Preserve the private library for FR-PEERSYNC-001#ac-library-baseline and ac-missing-audio.</remarks>
    internal static Guid VerifyReceiver(Guid agreement, Guid primary, DirectPeerReceivingRoot approved, bool separate, ReceiverObservation observed)
    {
        Assert.False(observed.StartBeforeChoice);
        Assert.False(observed.StartBeforeFolder);
        Assert.Equal(approved.AbsolutePath, observed.Folder);
        var request = Assert.IsType<StartDirectPeerSync>(observed.Started);
        Assert.Equal(agreement, request.AgreementId);
        Assert.Equal(5, request.ExpectedAgreementRevision);
        Assert.Equal(approved.Id, request.ReceivingRootId);
        Assert.Equal(separate ? DirectPeerCatalogChoice.CreateSeparateCatalog : DirectPeerCatalogChoice.UseEmptyCatalog, request.CatalogChoice);
        Assert.NotEqual(Guid.Empty, request.LocalCatalogId);
        Assert.Equal(!separate, request.LocalCatalogId == primary);
        return request.LocalCatalogId;
    }
}
