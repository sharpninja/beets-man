namespace BeetsMan.BuildAutomation;

/// <summary>Requires an explicit opt-in and external LAN preparation before handing tests to Nuke.</summary>
/// <remarks>2026-12-04: Keep the TEST-UNATTENDED-001 preflight independent of firewall configuration and test execution.</remarks>
internal static class LanTestPrerequisites
{
    internal static void RequirePrepared(string? networkFlag, Func<bool> hasLanInterface)
    {
        if (!string.Equals(networkFlag, "1", StringComparison.Ordinal))
            throw new InvalidOperationException("Prepare the lab network outside the test runner and set BEETSMAN_TEST_NETWORK=1 to run the LAN checks.");

        if (!hasLanInterface())
            throw new InvalidOperationException("The opt-in LAN lane requires an active non-loopback IPv4 interface that supports multicast.");
    }
}
