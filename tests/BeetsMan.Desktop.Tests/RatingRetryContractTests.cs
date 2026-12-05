using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Distinguishes an explicit recovery of the exact connected rating operation from an automatic or altered write.</summary>
public sealed class RatingRetryContractTests
{
    [Theory]
    [InlineData("track-rating-host-unreachable")]
    [InlineData("track-rating-host-timeout")]
    public void RetryableRatingFailurePreservesTheAcceptedState(string failureCode) => Verify(Mock(failureCode));

    [Theory]
    [InlineData("hidden feedback", "show its failure")]
    [InlineData("hidden retry", "expose an actionable retry")]
    [InlineData("automatic write", "wait for explicit retry")]
    [InlineData("optimistic rating", "retain both accepted occurrences")]
    [InlineData("new operation", "retry the exact operation")]
    [InlineData("wrong occurrence", "retry the exact operation")]
    [InlineData("wrong revision", "retry the exact operation")]
    [InlineData("unrelated change", "update only occurrences of the same track")]
    public void RatingRetryAssertionsRejectWrongFixture(string defect, string expected)
    {
        var correct = Mock("track-rating-host-unreachable");
        var attempt = correct.Attempts[0];
        var broken = defect switch
        {
            "hidden feedback" => correct with { VisibleFailure = null },
            "hidden retry" => correct with { RetryVisible = false },
            "automatic write" => correct with { BeforeRetry = [attempt, attempt] },
            "optimistic rating" => correct with { FailedRatings = [4, 3, 4] },
            "new operation" => correct with { Attempts = [attempt, attempt with { Operation = Guid.NewGuid() }] },
            "wrong occurrence" => correct with { Attempts = [attempt, attempt with { Occurrence = Guid.NewGuid() }] },
            "wrong revision" => correct with { Attempts = [attempt, attempt with { ExpectedRevision = 13 }] },
            "unrelated change" => correct with { RecoveredRatings = [4, 4, 4] },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.Contains(expected, Assert.ThrowsAny<XunitException>(() => Verify(broken)).Message, StringComparison.Ordinal);
    }

    internal static void Verify(Observation observed)
    {
        Assert.True(observed.VisibleFailure == observed.FailureCode, "Full Queue must show its failure.");
        Assert.True(observed.RetryVisible, "Full Queue must expose an actionable retry.");
        Assert.True(observed.BeforeRetry.SequenceEqual([observed.Expected]), "The first failure must wait for explicit retry.");
        Assert.True(observed.FailedRatings.SequenceEqual(new int?[] { 2, 3, 2 }), "The failure must retain both accepted occurrences.");
        Assert.NotEqual(Guid.Empty, observed.Expected.Operation);
        Assert.True(observed.Attempts.SequenceEqual([observed.Expected, observed.Expected]), "The action must retry the exact operation, track, occurrence and revision.");
        Assert.True(observed.RecoveredRatings.SequenceEqual(new int?[] { 4, 3, 4 }), "Success must update only occurrences of the same track.");
        Assert.True(observed.FeedbackCleared);
        Assert.True(observed.FavoritesUnchanged);
        Assert.True(observed.AudioUnchanged);
    }

    private static Observation Mock(string failure)
    {
        var intended = new RatingAttempt(Guid.NewGuid(), Guid.NewGuid(), 12, 4, Guid.NewGuid());
        return new(failure, failure, true, intended, [intended], [intended, intended], [2, 3, 2], [4, 3, 4], true, true, true);
    }

    internal sealed record RatingAttempt(Guid Track, Guid Occurrence, long ExpectedRevision, int? Rating, Guid Operation);

    internal sealed record Observation(string FailureCode, string? VisibleFailure, bool RetryVisible, RatingAttempt Expected,
        RatingAttempt[] BeforeRetry, RatingAttempt[] Attempts, int?[] FailedRatings, int?[] RecoveredRatings, bool FeedbackCleared,
        bool FavoritesUnchanged, bool AudioUnchanged);
}
