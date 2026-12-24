using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeMaintenanceRemovalResultAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises owner-stamped removal and retained-path observations independently of the actual panel.</summary>
/// <remarks>2026-12-13: TEST-NATIVELIBRARY-001#ac-mock-then-bind and FR-NATIVELIBRARY-001#ac-organize-remove.</remarks>
public sealed class NativeMaintenanceRemovalResultMockTests
{
    [Theory]
    [InlineData("verified", true)]
    [InlineData("missing audio", true)]
    [InlineData("wrong owner", true)]
    [InlineData("held", true)]
    [InlineData("missing rendered path", false)]
    [InlineData("wrong rendered path", false)]
    [InlineData("unverified retained claim", false)]
    public void ResultBindsTheVerifiedRetainedOwner(string scenario, bool valid)
    {
        var removed = NativeBulkMaintenanceScenario.Filtered[0];
        var other = NativeBulkMaintenanceScenario.Filtered[1];
        var applied = scenario != "held";
        var verified = scenario == "wrong owner" ? new[] { other.Id } : new[] { removed.Id };
        var inspectedAudio = scenario is "missing audio" or "unverified retained claim" ? null : removed.Path;
        var expected = scenario switch
        {
            "wrong owner" or "held" => new Result(null, null, null),
            "missing audio" or "unverified retained claim" => new Result("Night Drive · Removed", null, null),
            _ => new Result("Night Drive · Removed", NativeBulkMaintenanceScenario.OldNight, Retained)
        };
        var actual = applied && verified.Contains(removed.Id)
            ? new Result($"{removed.Title} · Removed", inspectedAudio, inspectedAudio is null ? null : Retained)
            : new(null, null, null);
        actual = scenario switch
        {
            "missing rendered path" => actual with { AudioPath = null },
            "wrong rendered path" => actual with { AudioPath = other.Path },
            "unverified retained claim" => actual with { AudioPath = removed.Path, AudioEffect = Retained },
            _ => actual
        };

        if (valid)
            Verify(expected, actual);
        else
            Assert.Contains(Guard, Assert.Throws<TrueException>(() => Verify(expected, actual)).Message, StringComparison.Ordinal);
    }
}
