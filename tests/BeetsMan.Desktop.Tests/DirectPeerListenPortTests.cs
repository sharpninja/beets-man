using BeetsMan.Desktop.Adapters.PeerSync;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the optional TCP listener setting used by a permanent LAN firewall rule.</summary>
/// <remarks>2026-11-30: Preserve automatic allocation for FR-PEERSYNC-001#ac-discovery and honor an explicit operator-selected port.</remarks>
public sealed class DirectPeerListenPortTests
{
    /// <summary>Checks the selected port or rejection and proves that an incorrect outcome fails the same assertion.</summary>
    /// <param name="setting">The application launch setting.</param>
    /// <param name="expectedPort">The accepted port, or null for an invalid setting.</param>
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("61489", 61489)]
    [InlineData("1024", 1024)]
    [InlineData("65535", 65535)]
    [InlineData("0", null)]
    [InlineData("1023", null)]
    [InlineData("65536", null)]
    [InlineData("+61489", null)]
    [InlineData(" 61489", null)]
    [InlineData("disabled", null)]
    public void LaunchSettingMatchesPortContract(string? setting, int? expectedPort)
    {
        AssertPort(expectedPort, DirectPeerDesktopNetwork.ReadListenPort(setting));
        var wrongOutcome = expectedPort is { } port ? new PortCase(setting, port + 1) : new PortCase(setting, 61489);
        Assert.Throws<EqualException>(() => AssertPort(expectedPort, wrongOutcome.Read(setting)));
    }

    private static void AssertPort(int? expected, int? observed) => Assert.Equal(expected, observed);

    private sealed record PortCase(string? ExpectedSetting, int? Result)
    {
        internal int? Read(string? setting)
        {
            Assert.Equal(ExpectedSetting, setting);
            return Result;
        }
    }
}
