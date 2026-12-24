using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed class NativeCatalogRepairToolkitMockTests
{
    [Fact]
    public void VerifiedRelocationRequiresExplicitDecisionBeforeOpening()
    {
        var input = NativeCatalogRepairToolkitEvidence.NewCase();
        var mock = new RepairPanelMock(input);
        mock.Preview();
        var preview = mock.Review;
        var beforeApply = mock.Accepted;
        mock.Apply(input.Review, input.Accepted);
        NativeCatalogRepairToolkitEvidence.AssertRelocation(
            input, new(preview, beforeApply, mock.Sent, mock.Accepted, mock.Refreshed, mock.Opened));
    }

    [Fact]
    public void CanceledAndForeignReviewsDoNotCommit()
    {
        var input = NativeCatalogRepairToolkitEvidence.NewCase();
        var mock = new RepairPanelMock(input);
        mock.Preview();
        mock.Cancel();
        mock.Apply(input.Review, input.Accepted);
        Assert.Equal(input.Review.ReviewId, mock.Canceled);
        Assert.Null(mock.Sent);
        Assert.Null(mock.Opened);
        mock.Preview();
        mock.Selected = input.Current with { LocalCatalogId = Guid.NewGuid() };
        mock.Apply(input.Review, input.Accepted);
        Assert.Null(mock.Sent);
        Assert.Null(mock.Opened);
    }

    [Theory]
    [InlineData("current-available")]
    [InlineData("foreign-scope")]
    [InlineData("old-location")]
    [InlineData("unmatched-location")]
    [InlineData("changed-config")]
    [InlineData("changed-root")]
    [InlineData("empty-verification")]
    public void RejectsReviewOutsideUnavailableOwnerAndRequestedPath(string drift)
    {
        var input = NativeCatalogRepairToolkitEvidence.NewCase();
        var mock = new RepairPanelMock(input);
        var returned = drift switch
        {
            "foreign-scope" => input.Review with { Current = input.Current with { ProfileId = Guid.NewGuid() } },
            "old-location" => input.Review with { Path = input.Current.Path },
            "unmatched-location" => input.Review with { Path = input.CandidatePath + ".other" },
            "changed-config" => input.Review with { ConfigurationPath = input.Current.ConfigurationPath + ".changed" },
            "changed-root" => input.Review with { MusicRoot = input.Current.MusicRoot + ".changed" },
            "empty-verification" => input.Review with { VerifiedItems = 0, VerifiedAlbums = 0 },
            _ => input.Review
        };
        mock.Unavailable = drift != "current-available";
        mock.Preview(returned);
        Assert.Null(mock.Review);
        Assert.Null(mock.Sent);
        Assert.Null(mock.Opened);
    }

    [Theory]
    [InlineData("original-revision")]
    [InlineData("foreign-owner")]
    [InlineData("foreign-profile")]
    [InlineData("wrong-path")]
    [InlineData("wrong-receipt")]
    [InlineData("unavailable")]
    [InlineData("wrong-active-owner")]
    public void RejectsUnprovedReadbacksOrActivation(string drift)
    {
        var input = NativeCatalogRepairToolkitEvidence.NewCase();
        var mock = new RepairPanelMock(input);
        mock.Preview();
        var returned = drift switch
        {
            "original-revision" => input.Accepted with { Revision = input.Current.Revision },
            "foreign-owner" => input.Accepted with { LocalCatalogId = Guid.NewGuid() },
            "foreign-profile" => input.Accepted with { ProfileId = Guid.NewGuid() },
            "wrong-path" => input.Accepted with { Path = input.Current.Path },
            "wrong-receipt" => input.Accepted with { MigrationReviewId = Guid.NewGuid() },
            _ => input.Accepted
        };
        mock.Apply(input.Review, returned, active: drift switch
        {
            "unavailable" => null,
            "wrong-active-owner" => input.Accepted with { LocalCatalogId = Guid.NewGuid() },
            _ => input.Accepted
        });
        Assert.Equal(input.Review.ReviewId, mock.Sent);
        Assert.Null(mock.Opened);
        Assert.Equal(drift is "unavailable" or "wrong-active-owner", mock.Refreshed is not null);
    }

    private sealed class RepairPanelMock(NativeCatalogRepairToolkitEvidence.Case input)
    {
        internal NativeCatalogRepairToolkitEvidence.Owner Selected { get; set; } = input.Current;
        internal bool Unavailable { get; set; } = true;
        internal NativeCatalogRepairToolkitEvidence.Review? Review { get; private set; }
        internal Guid? Canceled { get; private set; }
        internal Guid? Sent { get; private set; }
        internal NativeCatalogRepairToolkitEvidence.Owner? Accepted { get; private set; }
        internal NativeCatalogRepairToolkitEvidence.Owner? Refreshed { get; private set; }
        internal NativeCatalogRepairToolkitEvidence.Owner? Opened { get; private set; }

        internal void Preview(NativeCatalogRepairToolkitEvidence.Review? result = null)
        {
            var review = result ?? input.Review;
            if (Unavailable && review.Current == Selected && review.Path == input.CandidatePath && review.Path != Selected.Path &&
                review.ConfigurationPath == Selected.ConfigurationPath && review.MusicRoot == Selected.MusicRoot &&
                review.VerifiedItems + review.VerifiedAlbums > 0)
                Review = review;
        }

        internal void Cancel()
        {
            Canceled = Review?.ReviewId;
            Review = null;
        }

        internal void Apply(NativeCatalogRepairToolkitEvidence.Review review, NativeCatalogRepairToolkitEvidence.Owner binding) =>
            Apply(review, binding, active: binding);

        internal void Apply(NativeCatalogRepairToolkitEvidence.Review review, NativeCatalogRepairToolkitEvidence.Owner binding,
            NativeCatalogRepairToolkitEvidence.Owner? active)
        {
            if (!Unavailable || Review != review || Selected != review.Current)
                return;
            Sent = review.ReviewId;
            if (binding != (Selected with { Path = review.Path, Revision = Selected.Revision + 1 }))
                return;
            Accepted = Refreshed = binding;
            if (active == binding)
                Opened = active;
        }
    }
}

internal static class NativeCatalogRepairToolkitEvidence
{
    internal sealed record Owner(Guid ProfileId, Guid LibraryId, Guid LocalCatalogId, string ConfigurationPath, string Path,
        string MusicRoot, Guid? MigrationReviewId, long Revision);
    internal sealed record Review(Guid ReviewId, Owner Current, string ConfigurationPath, string Path, string MusicRoot, int VerifiedItems, int VerifiedAlbums);
    internal sealed record Case(Owner Current, string CandidatePath, Review Review)
    {
        internal Owner Accepted => Current with { Revision = Current.Revision + 1, Path = CandidatePath };
    }
    internal sealed record Observation(Review? Preview, Owner? BeforeApply, Guid? Submitted, Owner? Accepted, Owner? Refreshed, Owner? Opened);

    internal static Case NewCase()
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var current = new Owner(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Path.Combine(directory, "config.yaml"),
            Path.Combine(directory, "before.db"), directory, Guid.NewGuid(), Revision: 14);
        var candidate = Path.Combine(directory, "relocated.db");
        return new(current, candidate, new(Guid.NewGuid(), current, current.ConfigurationPath, candidate, current.MusicRoot, 19, 3));
    }

    internal static void AssertRelocation(Case input, Observation observed)
    {
        Assert.Equal(input.Review, observed.Preview);
        Assert.Null(observed.BeforeApply);
        Assert.Equal(input.Review.ReviewId, observed.Submitted);
        Assert.Equal(input.Accepted, observed.Accepted);
        Assert.Equal(input.Accepted, observed.Refreshed);
        Assert.Equal(input.Accepted, observed.Opened);
    }
}
