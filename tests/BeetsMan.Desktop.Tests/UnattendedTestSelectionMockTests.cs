using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the unattended Windows test selection contract against an independent fixture.</summary>
/// <remarks>2026-12-04: Cover TEST-UNATTENDED-001 and FR-UNATTENDED-001#ac-no-prompt and ac-explicit-lan-lane before changing Nuke.</remarks>
public sealed class UnattendedTestSelectionMockTests
{
    private const string Discovery = "DiscoverPeer";
    private const string Listener = "VerifyListener";

    /// <summary>Accepts only the explicit opt-in value for network-tagged tests on Windows.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("true")]
    [InlineData("1")]
    public void UnattendedWindowsTestSelection(string? networkFlag) =>
        VerifySelection(new SelectionFixture(), networkFlag);

    /// <summary>Checks that unsafe admission, incomplete opt-in, and firewall mutation are rejected.</summary>
    [Theory]
    [InlineData("AllowByDefault", null, "default test commands must exclude network-tagged cases")]
    [InlineData("AllowTruthy", "true", "default test commands must exclude network-tagged cases")]
    [InlineData("OmitListener", "1", "prepared lane must exercise discovery and listener")]
    [InlineData("AlterFirewall", "1", "tests must leave firewall configuration untouched")]
    [InlineData("IncludeLinuxOnly", null, "Windows must keep its platform selection")]
    public void SelectionRejectsWrongFixture(string defect, string? networkFlag, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifySelection(new SelectionFixture(defect), networkFlag));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Verifies Windows unit and integration selection and the separately prepared network workload.</summary>
    internal static void VerifySelection(ITestSelectionObservation source, string? networkFlag)
    {
        var unit = source.RunWindows(Lane.Unit, networkFlag);
        var integration = source.RunWindows(Lane.Integration, networkFlag);
        Assert.True(!unit.CaseNames.Contains("LinuxOnly", StringComparer.Ordinal) &&
            !integration.CaseNames.Contains("LinuxOnly", StringComparer.Ordinal),
            "Windows must keep its platform selection.");
        Assert.Contains("DesktopCommands", unit.CaseNames, StringComparer.Ordinal);
        Assert.Contains("HostAcceptsLibrary", integration.CaseNames, StringComparer.Ordinal);
        Assert.True(unit.FirewallOperations == 0 && integration.FirewallOperations == 0,
            "The tests must leave firewall configuration untouched.");

        if (networkFlag is "1")
        {
            Assert.True(integration.CaseNames.Contains(Discovery, StringComparer.Ordinal) &&
                integration.CaseNames.Contains(Listener, StringComparer.Ordinal) &&
                integration.DiscoveredPeer && integration.ListenerObserved,
                "The prepared lane must exercise discovery and listener checks.");
        }
        else
        {
            Assert.True(!unit.CaseNames.Any(IsNetwork) && !integration.CaseNames.Any(IsNetwork) &&
                !unit.DiscoveredPeer && !unit.ListenerObserved && !integration.DiscoveredPeer && !integration.ListenerObserved,
                "The default test commands must exclude network-tagged cases.");
        }
    }

    private static bool IsNetwork(string name) => name is Discovery or Listener or "ProbeNetworkOnWindows";

    /// <summary>Supplies selected cases and observed effects for the later build and native evidence.</summary>
    internal interface ITestSelectionObservation
    {
        LaneRun RunWindows(Lane lane, string? networkFlag);
    }

    internal enum Lane { Unit, Integration }
    internal sealed record LaneRun(string[] CaseNames, bool DiscoveredPeer, bool ListenerObserved, int FirewallOperations);

    private sealed class SelectionFixture(string? defect = null) : ITestSelectionObservation
    {
        private static readonly Case[] Cases =
        [
            new(Lane.Unit, "DesktopCommands"),
            new(Lane.Unit, "LinuxOnly", Linux: true),
            new(Lane.Unit, "ProbeNetworkOnWindows", Network: true),
            new(Lane.Integration, "HostAcceptsLibrary"),
            new(Lane.Integration, "LinuxOnly", Linux: true),
            new(Lane.Integration, Discovery, Network: true),
            new(Lane.Integration, Listener, Network: true)
        ];

        public LaneRun RunWindows(Lane lane, string? networkFlag)
        {
            var includeNetwork = networkFlag is "1" || defect is "AllowByDefault" ||
                (defect is "AllowTruthy" && bool.TryParse(networkFlag, out var flag) && flag);
            var selected = Cases.Where(test => test.Lane == lane && (!test.Linux || defect is "IncludeLinuxOnly"))
                .Where(test => !test.Network || includeNetwork)
                .Where(test => defect is not "OmitListener" || test.Name is not Listener)
                .Select(test => test.Name)
                .ToArray();
            return new(selected, selected.Contains(Discovery, StringComparer.Ordinal),
                selected.Contains(Listener, StringComparer.Ordinal), defect is "AlterFirewall" ? 1 : 0);
        }
    }

    private sealed record Case(Lane Lane, string Name, bool Linux = false, bool Network = false);
}
