using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the unattended Windows test selection contract against an independent fixture.</summary>
/// <remarks>2026-12-04: Cover TEST-UNATTENDED-001 and FR-UNATTENDED-001#ac-no-prompt and ac-explicit-lan-lane before changing Nuke.</remarks>
public sealed class UnattendedTestSelectionMockTests
{
    private const string Discovery = "DiscoverPeer";
    private const string Listener = "VerifyListener";
    private const string Unprepared = "lan-preparation-required";

    /// <summary>Accepts only the explicit opt-in value for network-tagged tests on Windows.</summary>
    /// <remarks>2026-12-04: Exercise default and prepared Windows selection for FR-UNATTENDED-001.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("true")]
    [InlineData("1")]
    public void UnattendedWindowsTestSelection(string? networkFlag) =>
        VerifySelection(new SelectionFixture(), networkFlag, prepared: networkFlag is "1");

    /// <summary>Reports the unmet LAN prerequisite without invoking discovery or listeners.</summary>
    /// <remarks>2026-12-04: Cover the unprepared opt-in flow for FR-UNATTENDED-001#ac-explicit-lan-lane.</remarks>
    [Fact]
    public void UnattendedWindowsTestSelectionReportsUnpreparedLan() =>
        VerifySelection(new SelectionFixture(), "1", prepared: false);

    /// <summary>Checks that unsafe admission, incomplete opt-in, and firewall mutation are rejected.</summary>
    /// <remarks>2026-12-04: Retain Windows selection and effect negative controls for TEST-UNATTENDED-001.</remarks>
    [Theory]
    [InlineData("AllowByDefault", null, "default test commands must exclude network-tagged cases")]
    [InlineData("AllowTruthy", "true", "default test commands must exclude network-tagged cases")]
    [InlineData("OmitListener", "1", "prepared lane must exercise discovery and listener")]
    [InlineData("ReportSelectedWithoutRunning", "1", "prepared lane must exercise discovery and listener")]
    [InlineData("WrongPeerObserved", "1", "prepared lane must exercise discovery and listener")]
    [InlineData("ListenerUnreachable", "1", "prepared lane must exercise discovery and listener")]
    [InlineData("AlterFirewall", "1", "tests must leave firewall configuration untouched")]
    [InlineData("IncludeLinuxOnly", null, "Windows must keep its platform selection")]
    public void SelectionRejectsWrongFixture(string defect, string? networkFlag, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifySelection(new SelectionFixture(defect), networkFlag, prepared: networkFlag is "1"));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Rejects a network workload that ignores preparation or silently skips it.</summary>
    /// <remarks>2026-12-04: Discriminate unprepared LAN outcomes for TEST-UNATTENDED-001.</remarks>
    [Theory]
    [InlineData("IgnorePreparation", "unprepared opt-in must report the unmet prerequisite")]
    [InlineData("SilentlySkipUnprepared", "unprepared opt-in must report the unmet prerequisite")]
    public void UnpreparedLanRejectsWrongFixture(string defect, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifySelection(new SelectionFixture(defect), "1", prepared: false));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Verifies Windows unit and integration selection and the separately prepared network workload.</summary>
    internal static void VerifySelection(ITestSelectionObservation source, string? networkFlag, bool prepared)
    {
        var firewallBefore = source.ReadFirewall();
        var unit = source.RunWindows(Lane.Unit, networkFlag, prepared);
        var integration = source.RunWindows(Lane.Integration, networkFlag, prepared);
        var firewallAfter = source.ReadFirewall();
        Assert.True(!unit.CaseNames.Contains("LinuxOnly", StringComparer.Ordinal) &&
            !integration.CaseNames.Contains("LinuxOnly", StringComparer.Ordinal),
            "Windows must keep its platform selection.");
        Assert.Contains("DesktopCommands", unit.CaseNames, StringComparer.Ordinal);
        Assert.Contains("HostAcceptsLibrary", integration.CaseNames, StringComparer.Ordinal);
        Assert.True(firewallBefore == firewallAfter && source.FirewallMutationAttempts.Count == 0,
            "The tests must leave firewall configuration untouched.");

        if (networkFlag is "1" && prepared)
        {
            Assert.True(integration.CaseNames.Contains(Discovery, StringComparer.Ordinal) &&
                integration.CaseNames.Contains(Listener, StringComparer.Ordinal) &&
                source.NetworkOperations.SequenceEqual([Discovery, Listener], StringComparer.Ordinal) &&
                integration.DiscoveredPeer is "lab-peer-b" && integration.ListenerEndpoint is "lab-peer-b/listener" &&
                integration.PreparationFeedback is null,
                "The prepared lane must exercise discovery and listener checks and observe the intended peer.");
        }
        else if (networkFlag is "1")
        {
            Assert.True(integration.PreparationFeedback is Unprepared && source.NetworkOperations.Count == 0 &&
                integration.DiscoveredPeer is null && integration.ListenerEndpoint is null,
                "An unprepared opt-in must report the unmet prerequisite without attempting the network workload.");
        }
        else
        {
            Assert.True(!unit.CaseNames.Any(IsNetwork) && !integration.CaseNames.Any(IsNetwork) &&
                source.NetworkOperations.Count == 0 &&
                unit.DiscoveredPeer is null && unit.ListenerEndpoint is null &&
                integration.DiscoveredPeer is null && integration.ListenerEndpoint is null &&
                integration.PreparationFeedback is null,
                "The default test commands must exclude network-tagged cases.");
        }
    }

    private static bool IsNetwork(string name) => name is Discovery or Listener or "ProbeNetworkOnWindows";

    /// <summary>Supplies selected cases and observed effects for the later build and native evidence.</summary>
    internal interface ITestSelectionObservation
    {
        LaneRun RunWindows(Lane lane, string? networkFlag, bool prepared);
        IReadOnlyList<string> NetworkOperations { get; }
        IReadOnlyList<string> FirewallMutationAttempts { get; }
        FirewallState ReadFirewall();
    }

    internal enum Lane { Unit, Integration }
    internal sealed record LaneRun(string[] CaseNames, string? DiscoveredPeer, string? ListenerEndpoint, string? PreparationFeedback);
    internal sealed record FirewallState(bool DomainEnabled, bool PrivateEnabled, bool PublicEnabled, string RuleDigest);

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

        private readonly LanProbe probe = new(
            defect is "WrongPeerObserved" ? "unrelated-peer" : "lab-peer-b",
            defect is "ListenerUnreachable" ? null : "lab-peer-b/listener");
        private readonly FirewallProbe firewall = new();

        public IReadOnlyList<string> NetworkOperations => probe.Operations;
        public IReadOnlyList<string> FirewallMutationAttempts => firewall.Attempts;
        public FirewallState ReadFirewall() => firewall.State;

        public LaneRun RunWindows(Lane lane, string? networkFlag, bool prepared)
        {
            var includeNetwork = networkFlag is "1" || defect is "AllowByDefault" ||
                (defect is "AllowTruthy" && bool.TryParse(networkFlag, out var flag) && flag);
            var selected = Cases.Where(test => test.Lane == lane && (!test.Linux || defect is "IncludeLinuxOnly"))
                .Where(test => !test.Network || includeNetwork)
                .Where(test => defect is not "OmitListener" || test.Name is not Listener)
                .Select(test => test.Name)
                .ToArray();
            if (includeNetwork && !prepared && defect is not "IgnorePreparation")
                return new(selected, null, null, defect is "SilentlySkipUnprepared" ? null : Unprepared);

            string? peer = null;
            string? endpoint = null;
            if (defect is "AlterFirewall" && lane is Lane.Integration)
            {
                var oldState = firewall.State;
                firewall.Configure(oldState with { PrivateEnabled = false });
                firewall.Configure(oldState);
            }
            if (defect is not "ReportSelectedWithoutRunning")
            {
                foreach (var test in selected)
                {
                    if (test is Discovery)
                        peer = probe.Discover();
                    if (test is Listener)
                        endpoint = probe.ConnectToListener();
                }
            }
            return new(selected, peer, endpoint, null);
        }
    }

    private sealed class LanProbe(string availablePeer, string? boundListener)
    {
        public List<string> Operations { get; } = [];

        public string Discover()
        {
            Operations.Add(Discovery);
            return availablePeer;
        }

        public string? ConnectToListener()
        {
            Operations.Add(Listener);
            return boundListener;
        }
    }

    private sealed class FirewallProbe
    {
        public List<string> Attempts { get; } = [];
        public FirewallState State { get; private set; } = new(true, true, true, "prepared-rules-v1");

        public void Configure(FirewallState state)
        {
            Attempts.Add(nameof(Configure));
            State = state;
        }
    }

    private sealed record Case(Lane Lane, string Name, bool Linux = false, bool Network = false);
}
