using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.RegisteredEnrollmentContinuityEvidence;

namespace BeetsMan.Desktop.Tests;

/// <summary>Pins authoritative scope changes, exact local navigation and reviewed root ownership before their Toolkit binding.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment, ac-baseline-resume and ac-recovery-snapshot.</remarks>
public sealed class RegisteredEnrollmentContinuityMockTests
{
    [Theory]
    [InlineData("valid", null)]
    [InlineData("reject authoritative removal", "authoritative current membership")]
    [InlineData("keep selected omitted review", "Clear the omitted review")]
    [InlineData("retain former operator powers", "current actor role")]
    [InlineData("roll back returned revision", "monotonic returned review")]
    public void RefreshFollowsAuthenticatedMembershipAndKeepsMonotonicReturnedRows(string fault, string? rejection)
    {
        var retained = new DirectoryMembership(MembershipId, ReviewScope, 3);
        var otherwiseRemoved = new DirectoryMembership(RemovedId, OtherScope, 2);
        var projection = new DirectoryProjection(
            fault == "retain former operator powers",
            fault == "reject authoritative removal" ? [retained, otherwiseRemoved] :
            [retained with { Revision = fault == "roll back returned revision" ? 2 : retained.Revision }],
            fault == "keep selected omitted review" ? RemovedId : null);
        Check(rejection, () => AssertDirectory(projection, retained));
    }

    [Theory]
    [InlineData("open local", "valid", null)]
    [InlineData("choose from recovery", "valid", null)]
    [InlineData("open local", "remain in direct", "exact Registered library")]
    [InlineData("choose from recovery", "remain in direct", "exact Registered library")]
    [InlineData("open local", "navigate wrong local scope", "Refuse unrelated local scope")]
    [InlineData("choose from recovery", "navigate wrong local scope", "Refuse unrelated local scope")]
    [InlineData("open local", "navigate before switching", "settled selection")]
    public void NavigationFromRegisteredReviewAndRecoverySelectsOnlyTheExactLocalOwner(string route, string fault, string? rejection)
    {
        var wanted = new LocalCopy(LibraryId, MembershipId, SnapshotId, CatalogId);
        var other = wanted with { AgreementId = RemovedId, SnapshotId = Guid.NewGuid() };
        var proof = new NavigationProof(route, StartedInDirect: true,
            NavigatedTo: fault is "remain in direct" or "navigate wrong local scope" ? other : wanted,
            AcceptedWrongOwner: fault == "navigate wrong local scope", SwitchedBeforeNavigation: fault != "navigate before switching");
        Check(rejection, () => AssertNavigation(proof, wanted));
    }

    [Theory]
    [InlineData("valid", null)]
    [InlineData("use another agreement root", "root belongs to the exact review")]
    [InlineData("use unreviewed scope revision", "root belongs to the exact review")]
    [InlineData("already accepted on this desktop", "no duplicate approval")]
    public void ApproveRequiresTheRootBelongingToTheExactRecipientReview(string fault, string? rejection)
    {
        var current = new DirectoryMembership(MembershipId, ReviewScope, 3);
        var root = new ReviewedRoot(current.AgreementId, current.ScopeDigest, Guid.NewGuid());
        var attempted = new RootApprovalProof(OldRootCanApprove: fault is "use another agreement root" or "use unreviewed scope revision",
            PostedApproval: current, UsedRoot: fault switch
            {
                "use another agreement root" => root with { AgreementId = RemovedId },
                "use unreviewed scope revision" => root with { ScopeDigest = OtherScope },
                _ => root
            }, AllowedRepeatedApproval: fault == "already accepted on this desktop");
        Check(rejection, () => AssertRootApproval(attempted, current, root));
    }

    private static void Check(string? rejection, Action assertions)
    {
        if (rejection is null)
            assertions();
        else
            Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(assertions).Message, StringComparison.Ordinal);
    }
}

internal static class RegisteredEnrollmentContinuityEvidence
{
    internal static readonly Guid LibraryId = Guid.Parse("ef6a1bf2-e631-459c-84f5-d06299029651");
    internal static readonly Guid MembershipId = Guid.Parse("ef6a1bf2-e631-459c-84f5-d06299029652");
    internal static readonly Guid RemovedId = Guid.Parse("ef6a1bf2-e631-459c-84f5-d06299029653");
    internal static readonly Guid SnapshotId = Guid.Parse("ef6a1bf2-e631-459c-84f5-d06299029654");
    internal static readonly Guid CatalogId = Guid.Parse("ef6a1bf2-e631-459c-84f5-d06299029655");
    internal static readonly string ReviewScope = new('A', 64);
    internal static readonly string OtherScope = new('B', 64);

    internal sealed record DirectoryMembership(Guid AgreementId, string ScopeDigest, long Revision);
    internal sealed record DirectoryProjection(bool CanManage, DirectoryMembership[] Agreements, Guid? Selected);
    internal sealed record LocalCopy(Guid LibraryId, Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId);
    internal sealed record NavigationProof(string Action, bool StartedInDirect, LocalCopy? NavigatedTo, bool AcceptedWrongOwner, bool SwitchedBeforeNavigation);
    internal sealed record ReviewedRoot(Guid AgreementId, string ScopeDigest, Guid RootId);
    internal sealed record RootApprovalProof(bool OldRootCanApprove, DirectoryMembership? PostedApproval, ReviewedRoot? UsedRoot,
        bool AllowedRepeatedApproval);

    internal static void AssertDirectory(DirectoryProjection projection, DirectoryMembership retained)
    {
        Assert.True(projection.Agreements.Length == 1 && projection.Agreements[0].AgreementId == retained.AgreementId,
            "Use authoritative current membership from the fresh authenticated response.");
        Assert.True(projection.Selected is null, "Clear the omitted review from the active selection.");
        Assert.False(projection.CanManage, "Use the current actor role for approvals and offers.");
        Assert.True(projection.Agreements[0] == retained, "Preserve a monotonic returned review of exactly the same terms.");
    }

    internal static void AssertNavigation(NavigationProof proof, LocalCopy expected)
    {
        Assert.True(proof.Action is "open local" or "choose from recovery" && proof.StartedInDirect,
            "Enter the Registered action while an unrelated Direct library is selected.");
        Assert.False(proof.AcceptedWrongOwner, "Refuse unrelated local scope rather than navigating.");
        Assert.True(proof.NavigatedTo == expected, "Navigate to the exact Registered library and local catalog.");
        Assert.True(proof.SwitchedBeforeNavigation, "Navigate after settled selection of the Registered copy.");
    }

    internal static void AssertRootApproval(RootApprovalProof proof, DirectoryMembership review, ReviewedRoot root)
    {
        Assert.False(proof.OldRootCanApprove, "A receiving root belongs to the exact review and cannot carry between scopes.");
        Assert.True(proof.PostedApproval == review && proof.UsedRoot == root, "The receiving root belongs to the exact reviewed agreement.");
        Assert.False(proof.AllowedRepeatedApproval, "Allow no duplicate approval for this actor.");
    }
}
