using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.MixedNativeBatchPublicationAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Models the exact pending approval and the independently observed effects of Revert.</summary>
/// <remarks>2026-12-15: FR-LIBRARY-002#ac-batch-revert and TR-NATIVELIBRARY-ARCH-001#ac-contract.</remarks>
public sealed class PrivateMixedBatchRevertMockTests
{
    [Theory]
    [InlineData("standalone")]
    [InlineData("legacy registered")]
    [InlineData("selected registered")]
    [InlineData("direct")]
    public void PrivatePreflightCanBeRevertedWithDisconnectedOwners(string owner)
    {
        var model = new Body(owner);
        var before = model.Reopen().Snapshot;
        VerifyPrivateRevert(before, model.Reopen().Revert(), model.Operation, model.Review, model.Children);
    }

    [Theory]
    [InlineData("exact private approval")]
    [InlineData("private rows cleared")]
    [InlineData("local only")]
    [InlineData("no published effect")]
    public void OracleRejectsIncorrectObservations(string failure)
    {
        var model = new Body("legacy registered");
        var before = model.Snapshot;
        var after = model.Revert();
        if (failure is "exact private approval")
            before = before with { Entered = true };
        if (failure is "private rows cleared")
            after = after with { Children = model.Children };
        if (failure is "local only")
            after = after with { OwnerCalls = 1 };
        if (failure is "no published effect")
            after = after with { NativeEffects = 1 };
        var error = Record.Exception(() => VerifyPrivateRevert(before, after, model.Operation, model.Review, model.Children));
        Assert.Contains(failure, Assert.IsAssignableFrom<XunitException>(error).Message, StringComparison.Ordinal);
    }

    private sealed record Body(string Owner)
    {
        internal Guid Operation { get; } = Guid.NewGuid();
        internal Guid Review { get; } = Guid.NewGuid();
        internal Guid[] Children { get; } = [Guid.NewGuid(), Guid.NewGuid()];
        internal PrivateRevertObservation Snapshot => new(Operation, Review, Children, false, false, 0, 0, 0);
        internal Body Reopen() => this with { };
        internal PrivateRevertObservation Revert() => new(null, null, [], false, true, 0, 0, 0);
    }
}
