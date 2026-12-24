using Xunit;
using static BeetsMan.Testing.RegisteredHostNativeRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Specifies the Registered Host's physical owner fence before native recovery.</summary>
/// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-durable-reconciliation rejects copied native identity on a different configured owner.</remarks>
public sealed class RegisteredHostPhysicalOwnerMockTests
{
    private static readonly PhysicalOwner Original = new("owner/config.yaml", "owner/library.db", "owner/music");
    private static readonly string Approval = new('B', 64);
    private const long FeedHead = 43;

    /// <summary>Checks each changed location and the unpinned version before any native call.</summary>
    /// <remarks>2026-12-06: TEST-LIBRARYREPLICA-001#ac-mock-then-bind exercises independent negative controls for retarget, calls, effects and publication.</remarks>
    [Theory]
    [InlineData("catalog", "", null)]
    [InlineData("configuration", "", null)]
    [InlineData("music", "", null)]
    [InlineData("all", "", null)]
    [InlineData("legacy", "", null)]
    [InlineData("legacy", "bind current owner", "retain the original owner and approved preparation")]
    [InlineData("catalog", "touch changed owner", "make no worker calls")]
    [InlineData("catalog", "advance feed", "leave feed and receipts unchanged")]
    [InlineData("catalog", "repeat effect", "receive one physical effect")]
    public void RevisitsOnlyTheExactPhysicalOwner(string changed, string defectiveObservation, string? rejectedAssertion)
    {
        var selected = changed switch
        {
            "catalog" => Original with { CatalogPath = "clone/library.db" },
            "configuration" => Original with { ConfigurationPath = "clone/config.yaml" },
            "music" => Original with { MusicRoot = "clone/music" },
            "all" => new("clone/config.yaml", "clone/library.db", "clone/music"),
            _ => Original
        };
        var pin = changed == "legacy" ? null : Original;
        var owner = new MockRegisteredOwner(pin);

        void Verify()
        {
            HoldsOriginalPhysicalOwner(owner.Reopen(selected, defectiveObservation), pin, Approval, FeedHead);
            var restored = owner.Reopen(Original, defectiveObservation);
            if (pin is null)
                HoldsOriginalPhysicalOwner(restored, null, Approval, FeedHead);
            else
                ReplaysOnRestoredPhysicalOwner(restored, Original, Approval, FeedHead);
        }

        if (rejectedAssertion is null)
            Verify();
        else
            Assert.Contains(rejectedAssertion, Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(Record.Exception(Verify)).Message,
                StringComparison.Ordinal);
    }

    private sealed class MockRegisteredOwner(PhysicalOwner? pinned)
    {
        internal PhysicalRecovery Reopen(PhysicalOwner current, string defect)
        {
            if (pinned == current)
                return new(pinned, Approval, false, [current, current], defect == "repeat effect" ? 2 : 1, FeedHead + 1, 1);
            return new(defect == "bind current owner" ? current : pinned, Approval, true,
                defect == "touch changed owner" ? [current] : [], 0, defect == "advance feed" ? FeedHead + 1 : FeedHead, 0);
        }
    }
}
