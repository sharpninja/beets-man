using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.MixedNativeBatchPublicationAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Validates the shared T3-01 batch assertions against an independent owner and durable journal.</summary>
/// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit and ac-batch-revert, FR-NATIVELIBRARY-001#ac-import-retag,
/// and TR-NATIVELIBRARY-ARCH-001#ac-contract require exact owner effects after sealed review.</remarks>
public sealed class MixedNativeBatchPublicationMockTests
{
    [Theory]
    [InlineData("standalone")]
    [InlineData("registered")]
    [InlineData("direct")]
    public void LateNativeFailureHoldsBothPublicationSurfaces(string owner)
    {
        var model = new Owner(owner);
        var failed = model.Commit(model.Approval, Failure.LateSource);
        VerifyHeldBeforeOrdinary(failed, model.Approval, "selected-source-readback-unavailable", [model.Approval.NativeSources[0]]);
        var reopened = model.Reopen();
        Assert.Equal(failed.AppliedSources, reopened.Observe().AppliedSources);
        VerifyDeniedTransition(failed, reopened.Revert(), "library-batch-commit-in-progress");
        var denied = reopened.Commit(model.Approval with { Origin = Guid.NewGuid() });
        VerifyDeniedTransition(failed, denied, "library-batch-origin-unavailable");
        Assert.Equal(model.Approval.NativeSources.Take(1), denied.AppliedSources);
        var complete = reopened.Commit(model.Approval);
        VerifyCompleted(complete, model.Approval, owner, 1);
        VerifyDeniedTransition(complete, reopened.Reopen().Commit(model.Approval), "committed");
    }

    [Theory]
    [InlineData("standalone")]
    [InlineData("registered")]
    [InlineData("direct")]
    public void WrongNativeReadbackCannotReleaseEitherOwner(string owner)
    {
        var model = new Owner(owner);
        var failed = model.Commit(model.Approval, Failure.WrongReceipt);
        VerifyHeldBeforeOrdinary(failed, model.Approval, "native-import-batch-receipt-mismatch", [model.Approval.NativeSources[0]]);
        Assert.Equal(model.Approval.NativeSources, failed.AppliedSources);
        var reopened = model.Reopen();
        var noAuthority = reopened.Commit(model.Approval, Failure.PermissionWithdrawn);
        VerifyDeniedTransition(failed, noAuthority, "native-management-write-unavailable");
        VerifyCompleted(reopened.Commit(model.Approval), model.Approval, owner, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RegisteredReopensOriginalOperationAfterDisconnectOrLostReply(bool receivedByOwner)
    {
        var model = new Owner("registered");
        var pending = model.Commit(model.Approval, receivedByOwner ? Failure.LostReply : Failure.Disconnected);
        VerifyAwaitingOrdinary(pending, model.Approval, receivedByOwner ? "library-batch-publication-pending" : "library-batch-host-unreachable",
            "registered", receivedByOwner);
        var reopened = model.Reopen();
        VerifyDeniedTransition(pending, reopened.Commit(model.Approval with { Operation = Guid.NewGuid() }),
            "library-batch-commit-in-progress");
        VerifyDeniedTransition(pending, reopened.Revert(), "library-batch-commit-in-progress");
        VerifyCompleted(reopened.Commit(model.Approval), model.Approval, "registered", 2);
        VerifyCompleted(reopened.Reopen().Commit(model.Approval), model.Approval, "registered", 2);
    }

    [Theory]
    [InlineData("standalone")]
    [InlineData("registered")]
    [InlineData("direct")]
    public void RejectedAdmissionLeavesRevertAvailableWithoutAnyOwnerEffect(string owner)
    {
        var model = new Owner(owner);
        var staged = model.Observe();
        var rejected = model.Commit(model.Approval with { Version = model.Approval.Version - 1 });
        VerifyDeniedTransition(staged, rejected, "stale-library-batch-review");
        VerifyUnenteredRevert(model.Reopen().Revert());
    }

    [Theory]
    [InlineData("owner-called")]
    [InlineData("ordinary-catalog")]
    [InlineData("ordinary-feed")]
    [InlineData("ordinary-receipt")]
    [InlineData("native-feed")]
    [InlineData("final-receipt")]
    [InlineData("forgotten-seal")]
    [InlineData("wrong-child-order")]
    public void HeldAssertionsRejectEveryPrematureEffectIndependently(string fault)
    {
        var model = new Owner("standalone");
        var failed = model.Commit(model.Approval, Failure.LateSource);
        var bad = fault switch
        {
            "owner-called" => failed with { OrdinaryAttempts = [model.OrdinaryCall] },
            "ordinary-catalog" => failed with { OrdinaryCatalog = [model.Approval.OrdinaryChild] },
            "ordinary-feed" => failed with { OrdinaryFeed = [model.Approval.OrdinaryChild] },
            "ordinary-receipt" => failed with { OrdinaryReceipt = model.Approval.Operation },
            "native-feed" => failed with { NativeFeed = [model.Approval.NativeSources[0]] },
            "final-receipt" => failed with { BatchReceipt = model.Approval.Operation },
            "forgotten-seal" => failed with { Seal = null },
            "wrong-child-order" => failed with { PendingChildren = [.. failed.PendingChildren.Reverse()] },
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        var expected = fault switch
        {
            "native-feed" or "final-receipt" => EarlyNative,
            "forgotten-seal" or "wrong-child-order" => LostSeal,
            _ => EarlyOrdinary
        };
        var exception = Assert.ThrowsAny<XunitException>(() => VerifyHeldBeforeOrdinary(bad, model.Approval,
            "selected-source-readback-unavailable", [model.Approval.NativeSources[0]]));
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("native-reapply")]
    [InlineData("wrong-owner")]
    [InlineData("wrong-operation")]
    [InlineData("missing-owner-readback")]
    [InlineData("ordinary-first")]
    [InlineData("duplicate-ordinary")]
    [InlineData("duplicate-native")]
    public void CompletionAssertionsRejectEveryWrongRecoveryIndependently(string fault)
    {
        var model = new Owner("registered");
        var complete = model.Commit(model.Approval);
        var bad = fault switch
        {
            "native-reapply" => complete with { AppliedSources = [.. complete.AppliedSources, complete.AppliedSources[0]] },
            "wrong-owner" => complete with { OrdinaryAttempts = [model.OrdinaryCall with { Owner = "standalone" }] },
            "wrong-operation" => complete with { OrdinaryAttempts = [model.OrdinaryCall with { Operation = Guid.NewGuid() }] },
            "missing-owner-readback" => complete with { VerifiedSources = [complete.VerifiedSources[0]] },
            "ordinary-first" => complete with { Events = ["ordinary-owner-entered", "all-native-verified", "native-delivery-released"] },
            "duplicate-ordinary" => complete with { OrdinaryFeed = [.. complete.OrdinaryFeed, complete.OrdinaryFeed[0]] },
            "duplicate-native" => complete with { NativeFeed = [.. complete.NativeFeed, complete.NativeFeed[0]] },
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        var expected = fault switch
        {
            "native-reapply" => ReplayedChild,
            "wrong-owner" or "wrong-operation" => WrongScope,
            "missing-owner-readback" => UnverifiedReadback,
            "ordinary-first" => EarlyOrdinary,
            _ => DuplicatePublication
        };
        var exception = Assert.ThrowsAny<XunitException>(() => VerifyCompleted(bad, model.Approval, "registered", 1));
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("revert-discarded-seal")]
    [InlineData("denied-owner-still-called")]
    public void EnteredAndDeniedTransitionsCannotEscapeOriginalApproval(string fault)
    {
        var model = new Owner("direct");
        var pending = model.Commit(model.Approval, Failure.LateSource);
        var reverted = fault == "revert-discarded-seal";
        var code = reverted ? "library-batch-commit-in-progress" : "native-management-write-unavailable";
        var bad = reverted
            ? pending with { Outcome = code, Seal = null, PendingChildren = [] }
            : pending with { Outcome = code, OrdinaryAttempts = [model.OrdinaryCall] };
        var exception = Assert.ThrowsAny<XunitException>(() => VerifyDeniedTransition(pending, bad, code));
        Assert.Contains(reverted ? PrematureRevert : WrongScope, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("standalone")]
    [InlineData("registered")]
    public void ActualPrematureOwnerCallIsObservedEvenWhenNativeReadbackFails(string owner)
    {
        var model = new Owner(owner);
        var failed = model.Commit(model.Approval, Failure.PublishOrdinaryFirst);
        Assert.Equal("selected-source-readback-unavailable", failed.Outcome);
        Assert.Equal([model.OrdinaryCall], failed.OrdinaryAttempts);
        Assert.Equal([model.Approval.OrdinaryChild], failed.OrdinaryCatalog);
        Assert.Equal([model.Approval.OrdinaryChild], failed.OrdinaryFeed);
        var exception = Assert.ThrowsAny<XunitException>(() => VerifyHeldBeforeOrdinary(failed, model.Approval,
            "selected-source-readback-unavailable", [model.Approval.NativeSources[0]]));
        Assert.Contains(EarlyOrdinary, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsActualHostWithdrawalDespiteLocalEnteredRevertRejection()
    {
        var model = new Owner("registered");
        var pending = model.Commit(model.Approval, Failure.LateSource);
        var wrongRevert = model.Reopen().Revert(withdrawBeforeEnteredCheck: true);
        Assert.Equal("library-batch-commit-in-progress", wrongRevert.Outcome);
        Assert.Equal([model.OrdinaryCall], wrongRevert.Withdrawals);
        var exception = Assert.ThrowsAny<XunitException>(() => VerifyDeniedTransition(pending,
            wrongRevert, "library-batch-commit-in-progress"));
        Assert.Contains(PrematureRevert, exception.Message, StringComparison.Ordinal);
    }

    private enum Failure { None, LateSource, WrongReceipt, Disconnected, LostReply, PermissionWithdrawn, PublishOrdinaryFirst }

    private sealed class Owner(string route)
    {
        private sealed class Journal
        {
            internal MixedBatchIdentity? Seal { get; set; }
            internal bool Staged { get; set; } = true;
            internal List<Guid> NativeEffects { get; } = [];
            internal List<Guid> NativeReadbacks { get; } = [];
            internal List<MixedBatchOwnerCall> Calls { get; } = [];
            internal List<MixedBatchOwnerCall> Withdrawals { get; } = [];
            internal List<Guid> OrdinaryCatalog { get; } = [];
            internal List<Guid> OrdinaryFeed { get; } = [];
            internal Guid? OrdinaryReceipt { get; set; }
            internal List<Guid> NativeFeed { get; } = [];
            internal Guid? BatchReceipt { get; set; }
            internal List<string> Events { get; } = [];
        }

        private Journal state = new();

        internal MixedBatchIdentity Approval { get; private init; } = new(
            Guid.NewGuid(), Guid.NewGuid(), route == "standalone" ? null : Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), 8, Guid.NewGuid(), Guid.NewGuid(), [Guid.NewGuid(), Guid.NewGuid()]);

        internal MixedBatchOwnerCall OrdinaryCall => new(route, Approval.Operation, Approval.Review, Approval.Version, Approval.OrdinaryChild);

        internal Owner Reopen() => new(route) { state = state, Approval = Approval };

        internal MixedBatchObservation Commit(MixedBatchIdentity request, Failure fault = Failure.None)
        {
            if (request.Origin != Approval.Origin || request.Library != Approval.Library || request.Agreement != Approval.Agreement)
                return Observe("library-batch-origin-unavailable");
            if (state.BatchReceipt == request.Operation && request == Approval)
                return Observe("committed");
            if (state.Seal is { } entered && request != entered)
                return Observe("library-batch-commit-in-progress");
            if (!state.Staged || request != Approval)
                return Observe("stale-library-batch-review");
            if (fault == Failure.PermissionWithdrawn)
                return Observe("native-management-write-unavailable");
            state.Seal = request;
            if (fault == Failure.PublishOrdinaryFirst)
                CommitOrdinary(request, Failure.None);

            foreach (var source in Approval.NativeSources)
            {
                if (state.NativeReadbacks.Contains(source))
                    continue;
                if (source == Approval.NativeSources[1] && fault is Failure.LateSource or Failure.PublishOrdinaryFirst)
                    return Observe("selected-source-readback-unavailable");
                if (!state.NativeEffects.Contains(source))
                    state.NativeEffects.Add(source);
                if (source == Approval.NativeSources[1] && fault == Failure.WrongReceipt)
                    return Observe("native-import-batch-receipt-mismatch");
                state.NativeReadbacks.Add(source);
            }
            if (!state.Events.Contains("all-native-verified"))
                state.Events.Add("all-native-verified");
            if (CommitOrdinary(request, fault) is { } unavailable)
                return Observe(unavailable);

            state.NativeFeed.AddRange(state.NativeReadbacks);
            state.Events.Add("native-delivery-released");
            state.BatchReceipt = request.Operation;
            state.Seal = null;
            state.Staged = false;
            return Observe("committed");
        }

        private string? CommitOrdinary(MixedBatchIdentity request, Failure fault)
        {
            state.Calls.Add(OrdinaryCall);
            state.Events.Add("ordinary-owner-entered");
            if (fault == Failure.Disconnected)
                return "library-batch-host-unreachable";
            if (state.OrdinaryReceipt is null)
            {
                state.OrdinaryCatalog.Add(request.OrdinaryChild);
                state.OrdinaryFeed.Add(request.OrdinaryChild);
                state.OrdinaryReceipt = request.Operation;
            }
            return fault == Failure.LostReply ? "library-batch-publication-pending" : null;
        }

        internal MixedBatchObservation Revert(bool withdrawBeforeEnteredCheck = false)
        {
            if (withdrawBeforeEnteredCheck && state.Seal is not null && route == "registered")
                state.Withdrawals.Add(OrdinaryCall);
            if (state.Seal is not null)
                return Observe("library-batch-commit-in-progress");
            state.Staged = false;
            return Observe("reverted");
        }

        internal MixedBatchObservation Observe(string outcome = "staged") => new(outcome, state.Seal,
            state.Staged ? [Approval.OrdinaryChild, Approval.NativeChild] : [], [.. state.NativeEffects], [.. state.NativeReadbacks],
            [.. state.Calls], [.. state.OrdinaryCatalog], [.. state.OrdinaryFeed], state.OrdinaryReceipt, [.. state.NativeFeed],
            state.BatchReceipt, [.. state.Events], [.. state.Withdrawals]);
    }
}
