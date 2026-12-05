using BeetsMan.BuildAutomation;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the production Nuke prerequisite without touching the host network.</summary>
/// <remarks>2026-12-04: Prove that TEST-UNATTENDED-001 rejects an unprepared opt-in before launching tests.</remarks>
public sealed class LanTestPrerequisitesTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("true")]
    public void MissingExplicitOptInRejectsBeforeCheckingInterfaces(string? flag)
    {
        var error = Assert.Throws<InvalidOperationException>(() => LanTestPrerequisites.RequirePrepared(flag,
            () => throw new InvalidOperationException("Unexpected interface check.")));
        Assert.Contains("set BEETSMAN_TEST_NETWORK=1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OptInWithoutUsableInterfaceReturnsThePreparationFailure()
    {
        var error = Assert.Throws<InvalidOperationException>(() => LanTestPrerequisites.RequirePrepared("1", () => false));
        Assert.Contains("active non-loopback IPv4 interface that supports multicast", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PreparedOptInCanRunTheSeparateLane() => LanTestPrerequisites.RequirePrepared("1", () => true);
}
