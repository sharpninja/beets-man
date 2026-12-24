using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectMixedBatchDispositionAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the approved mixed Direct batch hold and replay contract before using the production publisher.</summary>
/// <remarks>2026-12-06: TEST-LIBRARYREPLICA-001#ac-mock-then-bind checks distinct private effects, owner evidence and feed admission.</remarks>
public sealed class DirectMixedBatchDispositionMockTests
{
    private static readonly HeldEffect Approved = new(
        Guid.Parse("10000000-0000-0000-0000-000000000001"), Guid.Parse("20000000-0000-0000-0000-000000000002"),
        Guid.Parse("30000000-0000-0000-0000-000000000003"), Guid.Parse("40000000-0000-0000-0000-000000000004"),
        Guid.Parse("50000000-0000-0000-0000-000000000005"), Guid.Parse("60000000-0000-0000-0000-000000000006"),
        new string('A', 64), "native-before-record-changed", 28L, "Independent newer owner");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadyToRetryAndTerminalOwnerHoldDivergeAfterRestart(bool temporary) => Verify(Derive(temporary), Approved, temporary);

    [Theory]
    [InlineData("retry-terminal")]
    [InlineData("repeat-first-write")]
    [InlineData("release-seal")]
    [InlineData("publish-metadata")]
    [InlineData("publish-playlist")]
    [InlineData("foreign-agreement")]
    [InlineData("changed-approval")]
    [InlineData("discard-held-child")]
    [InlineData("retain-stale-observation")]
    [InlineData("overwrite-new-owner")]
    [InlineData("skip-retry")]
    public void RejectsBrokenMixedBatchEvidence(string broken)
    {
        var temporary = broken == "skip-retry";
        var observed = Derive(temporary);
        var wrong = broken switch
        {
            "retry-terminal" => observed with { FirstRetryable = true, SecondAttemptsOnReplay = 1 },
            "repeat-first-write" => observed with { FirstWrites = 2 },
            "release-seal" => observed with { SealAfterReplay = false },
            "publish-metadata" => observed with { NativeFeedAfterFirst = 1 },
            "publish-playlist" => observed with { PlaylistFeedAfterReplay = 1 },
            "foreign-agreement" => observed with { AfterReopen = Approved with { Agreement = Guid.Empty } },
            "changed-approval" => observed with { BeforeReopen = Approved with { ApprovalDigest = new string('B', 64) } },
            "discard-held-child" => observed with { AfterReopen = null },
            "retain-stale-observation" => observed with { AfterReopen = Approved with { ObservedRevision = 27L, ObservedTitle = "Second original" } },
            "overwrite-new-owner" => observed with { CurrentSecondTitle = "Second approved", SecondWrites = 1 },
            "skip-retry" => observed with { ReplaySucceeded = false, SecondAttemptsOnReplay = 0 },
            _ => throw new ArgumentOutOfRangeException(nameof(broken))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(wrong, Approved, temporary));
    }

    private static Observation Derive(bool temporary)
    {
        var source = new ApprovedOwner(Approved, temporary);
        source.CommitFirst();
        source.CommitSecond();
        var previous = source.Checkpoint();
        var reopened = new ApprovedOwner(Approved, temporary, previous);
        reopened.CommitSecond();
        return new(previous.ReadyToRetry, reopened.Published, false, previous.Sealed, !reopened.Published,
            reopened.FirstEffects, reopened.SecondEffects, reopened.Attempts, previous.MetadataFeed, previous.PlaylistFeed,
            reopened.Published ? 2 : 0, reopened.Published ? 1 : 0, reopened.Title, previous.Held, reopened.Held);
    }

    private sealed record Checkpoint(bool Sealed, bool ReadyToRetry, HeldEffect? Held, int FirstEffects, long MetadataFeed, int PlaylistFeed);

    private sealed class ApprovedOwner(HeldEffect approval, bool temporary, Checkpoint? saved = null)
    {
        internal int FirstEffects { get; private set; } = saved?.FirstEffects ?? 0;
        internal int SecondEffects { get; private set; }
        internal int Attempts { get; private set; }
        internal HeldEffect? Held { get; private set; } = saved?.Held;
        internal bool Published { get; private set; }
        internal string Title { get; private set; } = temporary ? "Second original" : "Independent newer owner";

        internal void CommitFirst() => FirstEffects++;

        internal void CommitSecond()
        {
            if (Held is not null) return;
            Attempts++;
            if (!temporary) Held = approval;
            if (saved is null || Held is not null) return;
            SecondEffects++;
            Title = "Second approved";
            Published = true;
        }

        internal Checkpoint Checkpoint() => new(true, Held is null && !Published, Held, FirstEffects, 0, 0);
    }
}
