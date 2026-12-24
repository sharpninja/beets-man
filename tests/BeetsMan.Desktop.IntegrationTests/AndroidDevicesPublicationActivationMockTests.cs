using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed class AndroidDevicesPublicationActivationMockTests
{
    /// <summary>Verifies the acknowledged compact-list route and rejects selecting its tab before activation resets it.</summary>
    [Theory]
    [InlineData("publish from list", null)]
    [InlineData("early publication route", "wait for publication acknowledgment")]
    [InlineData("activation resets Android selection", "The acknowledged publication must open Android Devices.")]
    [Trait("Category", "Integration")]
    public Task CompactPublicationSelectsAndroidAfterActivation(string fixture, string? rejection) =>
        AndroidDevicesScreenTests.VerifySelectedDeviceAndAcknowledgedProgressAsync(fixture, fromList: true, rejection);
}
