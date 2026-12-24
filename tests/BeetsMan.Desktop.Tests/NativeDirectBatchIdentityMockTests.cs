using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Validates the selected Direct batch observations against independent expected results.</summary>
public sealed class NativeDirectBatchIdentityMockTests
{
    [Theory]
    [InlineData("accepted")]
    [InlineData("agreement substituted for library")]
    [InlineData("wrong commit library")]
    [InlineData("wrong mode target")]
    [InlineData("wrong commit target")]
    [InlineData("late mode displayed")]
    [InlineData("late commit displayed")]
    [InlineData("ordinary mode leaked")]
    public void ExactModeAndCommitIdentityRejectsIncorrectObservations(string scenario)
    {
        var actual = Fixture.Expected;
        actual = scenario switch
        {
            "accepted" => actual,
            "agreement substituted for library" => actual with { Mode = actual.Mode! with { LibraryId = Fixture.First.AgreementId } },
            "wrong commit library" => actual with { Commit = actual.Commit! with { LibraryId = Fixture.First.AgreementId } },
            "wrong mode target" => actual with { ModeTarget = Fixture.Second },
            "wrong commit target" => actual with { CommitTarget = Fixture.Second },
            "late mode displayed" => actual with { CurrentMode = actual.Mode },
            "late commit displayed" => actual with { CurrentCommit = actual.Commit },
            "ordinary mode leaked" => actual with { OrdinaryModes = 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        if (scenario == "accepted")
            Fixture.Verify(actual);
        else
            Assert.ThrowsAny<XunitException>(() => Fixture.Verify(actual));
    }

    internal static class Fixture
    {
        internal static readonly Guid Library = Guid.Parse("10000000-0000-0000-0000-000000000001");
        internal static readonly DirectPeerCatalogTarget First = new(Guid.Parse("20000000-0000-0000-0000-000000000001"),
            Guid.Parse("30000000-0000-0000-0000-000000000001"));
        internal static readonly DirectPeerCatalogTarget Second = new(Guid.Parse("20000000-0000-0000-0000-000000000002"),
            Guid.Parse("30000000-0000-0000-0000-000000000002"));
        internal static readonly LibraryBatchVersion FirstVersion = new(Guid.Parse("40000000-0000-0000-0000-000000000001"), 3);
        internal static readonly LibraryBatchVersion SecondVersion = new(Guid.Parse("40000000-0000-0000-0000-000000000002"), 3);
        internal static readonly Guid Operation = Guid.Parse("50000000-0000-0000-0000-000000000001");
        internal static readonly LibraryBatchMode FirstMode = new(Library, FirstVersion.BatchId, FirstVersion.Revision, 1, false);
        internal static readonly LibraryBatchMode SecondMode = new(Library, SecondVersion.BatchId, SecondVersion.Revision, 1, false);
        internal static readonly LibraryBatchCommitReceipt FirstCommit = new(Library, FirstVersion, Operation, 7);

        internal static Observation Expected => new(FirstMode, FirstCommit, First, First, SecondMode, null, 0);

        internal static void Verify(Observation actual, Guid? dispatchedOperation = null)
        {
            Assert.Equal(FirstMode, actual.Mode);
            Assert.Equal(FirstCommit with { OperationId = dispatchedOperation ?? Operation }, actual.Commit);
            Assert.Equal(First, actual.ModeTarget);
            Assert.Equal(First, actual.CommitTarget);
            Assert.Equal(SecondMode, actual.CurrentMode);
            Assert.Null(actual.CurrentCommit);
            Assert.Equal(0, actual.OrdinaryModes);
        }
    }

    internal sealed record Observation(LibraryBatchMode? Mode, LibraryBatchCommitReceipt? Commit,
        DirectPeerCatalogTarget? ModeTarget, DirectPeerCatalogTarget? CommitTarget,
        LibraryBatchMode? CurrentMode, LibraryBatchCommitReceipt? CurrentCommit, int OrdinaryModes);
}
