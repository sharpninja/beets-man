using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeBulkMaintenanceBindingTests
{
    /// <summary>Verifies the exact full filtered selection after native moves, retaining all unselected bytes.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove bind the admitted full-selection Move branch.</remarks>
    [Fact]
    public async Task FullFilteredOrganizationMovesEveryReviewedTrack()
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var targets = NativeBulkMaintenanceScenario.Filtered;
        var before = new Dictionary<Guid, string>();
        foreach (var track in targets)
            before.Add(track.Id, await owner.HashAsync(track.Path));
        var outside = await owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile);
        var occupied = await owner.HashAsync(NativeBulkMaintenanceScenario.OccupiedNight);
        var review = await owner.OpenReviewAsync(NativeMaintenanceAction.Move, [.. targets.Select(track => track.Id)]);
        Assert.Equal(targets.Select(track => (track.Id, track.Path)), review.Items.Select(item => (item.Entity.StableId, item.Source!.RelativePath)));
        var applied = await owner.ConfirmAsync(review, Guid.NewGuid(), null);
        Assert.Equal(NativeMaintenanceStatus.Applied, applied.Status);
        Assert.Equal(targets.Select(track => track.Id), applied.VerifiedItems);

        var reread = await owner.InspectAsync();
        foreach (var target in review.Items)
        {
            Assert.False(File.Exists(owner.PathOf(target.Source!.RelativePath)));
            Assert.Equal(before[target.Entity.StableId], await owner.HashAsync(target.ProposedPath!));
            Assert.Equal(target.ProposedPath, Assert.Single(reread.Items, item => item.NativeKey == target.Entity.Before.NativeKey).RelativeAudioPath);
        }
        Assert.Equal(occupied, await owner.HashAsync(NativeBulkMaintenanceScenario.OccupiedNight));
        Assert.Equal(outside, await owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile));
    }

    /// <summary>Rejects invalidated configuration and a changed independent native snapshot before touching reviewed media.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review rechecks the native catalog version and effective configuration.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerRevisionAndNamingChangesRejectTheExactOriginalApproval(bool configuration)
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var track = NativeBulkMaintenanceScenario.Filtered[0];
        var original = await owner.HashAsync(track.Path);
        var review = await owner.OpenReviewAsync(NativeMaintenanceAction.Move, [track.Id]);
        if (configuration)
            await owner.ChangeNamingAsync();
        else
            await owner.ChangeAlbumFromNativeOwnerAsync(review, NativeBulkMaintenanceScenario.OpenWater, "Indie Rock");

        var refused = await owner.ConfirmAsync(review, Guid.NewGuid(), null);
        Assert.Equal(NativeMaintenanceStatus.Stale, refused.Status);
        Assert.Empty(refused.VerifiedItems);
        Assert.Equal(original, await owner.HashAsync(track.Path));
        Assert.False(File.Exists(owner.PathOf(NativeBulkMaintenanceScenario.KeepBothNight)));
        Assert.Equal(track.Path, Assert.Single((await owner.InspectAsync()).Items, item => item.NativeKey == review.Items[0].Entity.Before.NativeKey).RelativeAudioPath);
    }

    /// <summary>Rechecks identical approved audio existence and owner before a catalog-only repoint.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove distinguishes source policy from the explicit existing destination.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepointRejectsReplacedOrMissingExistingTarget(bool missing)
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var track = NativeBulkMaintenanceScenario.Filtered[0];
        var source = await owner.HashAsync(track.Path);
        var destination = NativeBulkMaintenanceScenario.OccupiedNight;
        File.Copy(owner.PathOf(track.Path), owner.PathOf(destination), overwrite: true);
        var review = await owner.OpenReviewAsync(NativeMaintenanceAction.Repoint, [track.Id]);

        if (missing)
            File.Delete(owner.PathOf(destination));
        else
            File.Copy(owner.PathOf(NativeBulkMaintenanceScenario.OtherFile), owner.PathOf(destination), overwrite: true);
        var expected = missing ? null : await owner.HashAsync(destination);
        var result = await owner.ConfirmAsync(review, Guid.NewGuid(), null);
        Assert.Equal(NativeMaintenanceStatus.CollisionChanged, result.Status);
        Assert.Empty(result.VerifiedItems);
        Assert.Equal(source, await owner.HashAsync(track.Path));
        Assert.Equal(expected, File.Exists(owner.PathOf(destination)) ? await owner.HashAsync(destination) : null);
        Assert.Equal(track.Path, Assert.Single((await owner.InspectAsync()).Items, item => item.NativeKey == review.Items[0].Entity.Before.NativeKey).RelativeAudioPath);
    }

    /// <summary>Fences an independently changed original even when the separate deletion approval remains present.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove pins exact media bytes and identity.</remarks>
    [Fact]
    public async Task SeparatelyApprovedDeletionNeverRemovesAChangedOriginal()
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var track = NativeBulkMaintenanceScenario.Filtered[0];
        var review = await owner.OpenReviewAsync(NativeMaintenanceAction.DeleteAudio, [track.Id]);
        var approval = (await owner.ApproveAsync(review))!;
        File.Copy(owner.PathOf(NativeBulkMaintenanceScenario.OtherFile), owner.PathOf(track.Path), overwrite: true);
        var replaced = await owner.HashAsync(track.Path);
        var result = await owner.ConfirmAsync(review, Guid.NewGuid(), approval.ConsentId);
        Assert.Equal(NativeMaintenanceStatus.Stale, result.Status);
        Assert.Empty(result.VerifiedItems);
        Assert.Equal(replaced, await owner.HashAsync(track.Path));
        Assert.Contains((await owner.InspectAsync()).Items, item => item.NativeKey == review.Items[0].Entity.Before.NativeKey);
    }

    private sealed partial class Fixture
    {
        internal async Task ChangeNamingAsync()
        {
            var prior = await File.ReadAllTextAsync(paths.ConfigurationPath, token);
            var changed = prior.Replace("Organized/", "Other naming/", StringComparison.Ordinal);
            Assert.NotEqual(prior, changed);
            await File.WriteAllTextAsync(paths.ConfigurationPath, changed, token);
        }

        internal async Task ChangeAlbumFromNativeOwnerAsync(NativeMaintenanceReview review, Guid albumId, string genre)
        {
            var selected = Assert.Single(review.Albums, album => album.StableId == albumId);
            var change = new NativeMaintenanceFieldDelta(new("genre", NativeFieldKind.Text, selected.Before.Genre),
                new("genre", NativeFieldKind.Text, genre));
            var expected = review with
            {
                Action = NativeMaintenanceAction.WriteCatalogTags,
                Albums = [selected with { Fields = [change] }],
                Items = [],
                Collisions = [],
                Version = review.Version with { ReviewId = Guid.NewGuid(), ReviewDigest = string.Empty }
            };
            expected = expected with { Version = expected.Version with { ReviewDigest = expected.ComputeDigest() } };
            var result = await worker.ExecuteAsync(new(NativeWorkerOperation.ApplyMaintenance, paths,
                Maintenance: new(expected.Scope, Guid.NewGuid(), ImmutableArray<long>.Empty, expected, [selected.Before.NativeKey])), token);
            Assert.True(result.Status == NativeWorkerStatus.Success, result.Code);
            Assert.Equal(genre, Assert.Single(result.Maintenance!.Albums).Genre);
        }
    }
}
