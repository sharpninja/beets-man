using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeBulkMaintenanceScenario;

namespace BeetsMan.Testing;

/// <summary>Checks approved behavior with an independent stateful owner before binding the same scenarios to beets.</summary>
/// <remarks>2026-12-12: TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
public sealed class NativeBulkMaintenanceMockTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task BulkReviewPinsExactTargets(bool applyRefreshed) =>
        NativeBulkMaintenanceScenario.BulkReviewPinsExactTargets(new NativeBulkMaintenanceMockOwner(), applyRefreshed);

    [Theory]
    [InlineData(nameof(ReviewedNativeAction.Move), false)]
    [InlineData(nameof(ReviewedNativeAction.Move), true)]
    [InlineData(nameof(ReviewedNativeAction.Copy), true)]
    [InlineData(nameof(ReviewedNativeAction.Repoint), true)]
    [InlineData(nameof(ReviewedNativeAction.RemoveCatalog), true)]
    [InlineData(nameof(ReviewedNativeAction.DeleteAudio), true)]
    public Task NativeOrganizationAndRemovalPreview(string action, bool narrow) =>
        NativeBulkMaintenanceScenario.NativeOrganizationAndRemovalPreview(new NativeBulkMaintenanceMockOwner(),
            Enum.Parse<ReviewedNativeAction>(action), narrow);

    [Theory]
    [InlineData(nameof(ReviewedNativeAction.Move), nameof(NativeReviewChange.CatalogVersion), nameof(NativeReviewStatus.Stale))]
    [InlineData(nameof(ReviewedNativeAction.Move), nameof(NativeReviewChange.TargetVersion), nameof(NativeReviewStatus.Stale))]
    [InlineData(nameof(ReviewedNativeAction.Move), nameof(NativeReviewChange.OccupiedFile), nameof(NativeReviewStatus.CollisionChanged))]
    [InlineData(nameof(ReviewedNativeAction.Move), nameof(NativeReviewChange.SourceFile), nameof(NativeReviewStatus.Stale))]
    [InlineData(nameof(ReviewedNativeAction.Move), nameof(NativeReviewChange.NewCollision), nameof(NativeReviewStatus.CollisionChanged))]
    [InlineData(nameof(ReviewedNativeAction.Repoint), nameof(NativeReviewChange.MissingDestination), nameof(NativeReviewStatus.CollisionChanged))]
    [InlineData(nameof(ReviewedNativeAction.Repoint), nameof(NativeReviewChange.OccupiedFile), nameof(NativeReviewStatus.CollisionChanged))]
    [InlineData(nameof(ReviewedNativeAction.Move), nameof(NativeReviewChange.NamingRules), nameof(NativeReviewStatus.Stale))]
    [InlineData(nameof(ReviewedNativeAction.DeleteAudio), nameof(NativeReviewChange.SourceFile), nameof(NativeReviewStatus.Stale))]
    public Task NativeOrganizationRejectsChangedReview(string action, string change, string rejection) =>
        NativeBulkMaintenanceScenario.NativeOrganizationRejectsChangedReview(new NativeBulkMaintenanceMockOwner(),
            Enum.Parse<ReviewedNativeAction>(action), Enum.Parse<NativeReviewChange>(change), Enum.Parse<NativeReviewStatus>(rejection));

    [Theory]
    [InlineData(nameof(NativeBulkMockDefect.DropLastTarget), "review shows the exact ordered targets and source paths")]
    [InlineData(nameof(NativeBulkMockDefect.SwapTargets), "review shows the exact ordered targets and source paths")]
    [InlineData(nameof(NativeBulkMockDefect.AcceptStaleReview), nameof(NativeReviewStatus.Stale))]
    public async Task BulkReviewAssertionDetectsWrongOwner(string defect, string expected)
    {
        var fake = new NativeBulkMaintenanceMockOwner(Enum.Parse<NativeBulkMockDefect>(defect));
        var rejected = await Assert.ThrowsAnyAsync<XunitException>(() =>
            NativeBulkMaintenanceScenario.BulkReviewPinsExactTargets(fake, true));
        Assert.Contains(expected, rejected.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(nameof(NativeBulkMockDefect.WrongPath), nameof(ReviewedNativeAction.Move), "review shows the exact authorized path effect")]
    [InlineData(nameof(NativeBulkMockDefect.HideCollision), nameof(ReviewedNativeAction.Move), OccupiedNight)]
    [InlineData(nameof(NativeBulkMockDefect.CopyChangesCatalog), nameof(ReviewedNativeAction.Copy), "(catalog)")]
    [InlineData(nameof(NativeBulkMockDefect.RepointMovesAudio), nameof(ReviewedNativeAction.Repoint), "(files)")]
    [InlineData(nameof(NativeBulkMockDefect.RemoveCatalogDeletesFile), nameof(ReviewedNativeAction.RemoveCatalog), "(files)")]
    [InlineData(nameof(NativeBulkMockDefect.DeleteWithoutSeparateApproval), nameof(ReviewedNativeAction.DeleteAudio), nameof(NativeReviewStatus.SeparateDeletionApprovalRequired))]
    [InlineData(nameof(NativeBulkMockDefect.OmitReceiptTarget), nameof(ReviewedNativeAction.Move), "receipt contains the exact verified targets in review order")]
    public async Task OrganizationAssertionDetectsWrongOwner(string defect, string action, string expected)
    {
        var fake = new NativeBulkMaintenanceMockOwner(Enum.Parse<NativeBulkMockDefect>(defect));
        var rejected = await Assert.ThrowsAnyAsync<XunitException>(() =>
            NativeBulkMaintenanceScenario.NativeOrganizationAndRemovalPreview(fake, Enum.Parse<ReviewedNativeAction>(action), true));
        Assert.Contains(expected, rejected.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(nameof(NativeBulkMockDefect.AcceptChangedCollision), nameof(NativeReviewChange.OccupiedFile),
        nameof(NativeReviewStatus.CollisionChanged), nameof(NativeReviewStatus.CollisionChanged))]
    [InlineData(nameof(NativeBulkMockDefect.WritesBeforeStaleRejection), nameof(NativeReviewChange.TargetVersion),
        nameof(NativeReviewStatus.Stale), "rejected approval must leave both owners as observed before the command")]
    public async Task ChangedReviewAssertionDetectsAnOwnerThatAppliesAnyway(string defect, string change, string rejection, string expected)
    {
        var fake = new NativeBulkMaintenanceMockOwner(Enum.Parse<NativeBulkMockDefect>(defect));
        var rejected = await Assert.ThrowsAnyAsync<XunitException>(() =>
            NativeBulkMaintenanceScenario.NativeOrganizationRejectsChangedReview(fake, ReviewedNativeAction.Move,
                Enum.Parse<NativeReviewChange>(change), Enum.Parse<NativeReviewStatus>(rejection)));
        Assert.Contains(expected, rejected.Message, StringComparison.Ordinal);
    }

    /// <summary>Proves a changed disposition invalidates an approval independently of all file and catalog evidence.</summary>
    /// <remarks>2026-12-12: F2, FR-NATIVELIBRARY-001#ac-bulk-review and FR-NATIVELIBRARY-001#ac-organize-remove.</remarks>
    [Theory]
    [InlineData(nameof(ReviewedNativeAction.Move))]
    [InlineData(nameof(ReviewedNativeAction.Copy))]
    public Task NativeCollisionDispositionIsPinned(string action) =>
        NativeBulkMaintenanceScenario.NativeCollisionDispositionIsPinned(new NativeBulkMaintenanceMockOwner(), Enum.Parse<ReviewedNativeAction>(action));

    [Theory]
    [InlineData(nameof(NativeBulkMockDefect.OmitCollisionDecision), "review shows the saved collision disposition and revision")]
    [InlineData(nameof(NativeBulkMockDefect.IgnoreSubmittedCollisionChoice), nameof(NativeReviewStatus.CollisionChanged))]
    [InlineData(nameof(NativeBulkMockDefect.IgnoreChangedCollisionChoice), nameof(NativeReviewStatus.CollisionChanged))]
    [InlineData(nameof(NativeBulkMockDefect.IgnoreCollisionDecisionRevision), nameof(NativeReviewStatus.CollisionChanged))]
    public async Task CollisionDispositionAssertionRejectsWrongOwner(string defect, string expected)
    {
        var fake = new NativeBulkMaintenanceMockOwner(Enum.Parse<NativeBulkMockDefect>(defect));
        var rejected = await Assert.ThrowsAnyAsync<XunitException>(() =>
            NativeBulkMaintenanceScenario.NativeCollisionDispositionIsPinned(fake, ReviewedNativeAction.Copy));
        Assert.Contains(expected, rejected.Message, StringComparison.Ordinal);
    }

    /// <summary>Proves that explicit scoped consent is issued separately and invalidated by a new review revision.</summary>
    /// <remarks>2026-12-12: F5 and FR-NATIVELIBRARY-001#ac-organize-remove.</remarks>
    [Fact]
    public Task ExplicitAudioDeletionRequiresCurrentScopedConsent() =>
        NativeBulkMaintenanceScenario.ExplicitAudioDeletionRequiresCurrentScopedConsent(new NativeBulkMaintenanceMockOwner());

    [Theory]
    [InlineData(nameof(NativeBulkMockDefect.DeleteWithoutSeparateApproval), nameof(NativeReviewStatus.SeparateDeletionApprovalRequired))]
    [InlineData(nameof(NativeBulkMockDefect.ReuseReviewIdForDeletionConsent), "distinct issued identifier")]
    [InlineData(nameof(NativeBulkMockDefect.WrongDeletionLibrary), "scoped to the exact library, reviewed plan and catalog revision")]
    [InlineData(nameof(NativeBulkMockDefect.WrongDeletionBytes), "bind exact native targets, source paths, revisions and bytes")]
    [InlineData(nameof(NativeBulkMockDefect.AcceptOtherTargetDeletionConsent), nameof(NativeReviewStatus.SeparateDeletionApprovalRequired))]
    [InlineData(nameof(NativeBulkMockDefect.AcceptSupersededDeletionConsent), nameof(NativeReviewStatus.SeparateDeletionApprovalRequired))]
    public async Task AudioDeletionConsentAssertionRejectsWrongOwner(string defect, string expected)
    {
        var fake = new NativeBulkMaintenanceMockOwner(Enum.Parse<NativeBulkMockDefect>(defect));
        var rejected = await Assert.ThrowsAnyAsync<XunitException>(() =>
            NativeBulkMaintenanceScenario.ExplicitAudioDeletionRequiresCurrentScopedConsent(fake));
        Assert.Contains(expected, rejected.Message, StringComparison.Ordinal);
    }
}
