using System.Net;
using BeetsMan.Desktop.Adapters.PeerSync;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Binds the verified discovery assertions to the production DNS-SD wire adapter.</summary>
/// <remarks>2026-11-29: Apply TEST-PEERSYNC-001 to independently assembled compressed packets and packets written by the app.</remarks>
public sealed class DirectPeerDnsSdTests
{
    /// <summary>Reads compressed records and checks the advertisement, goodbye, browse and all rejection cases.</summary>
    [Fact]
    public void DiscoveryPackets_MatchIndependentWireFixtures()
    {
        DirectPeerDnsSdMockTests.VerifyAnnouncement(Observe(DirectPeerDnsSdMockTests.Response()));
        DirectPeerDnsSdMockTests.VerifyAnnouncement(Observe(DirectPeerDnsSdMockTests.Response(ttl: uint.MaxValue)));
        DirectPeerDnsSdMockTests.VerifyGoodbye(Observe(DirectPeerDnsSdMockTests.Response(ttl: 0)));
        DirectPeerDnsSdMockTests.VerifyRejections(Observe);
        DirectPeerDnsSdMockTests.VerifyBrowse(DirectPeerDnsSdPacket.IsBrowse(DirectPeerDnsSdMockTests.Browse()),
            DirectPeerDnsSdPacket.IsBrowse(DirectPeerDnsSdMockTests.Response()));
    }

    /// <summary>Writes uncompressed query, advertisement and goodbye packets for the supported route and rejects invalid local input.</summary>
    [Fact]
    public void DiscoveryPackets_WriteTheScopedFields()
    {
        var expected = DirectPeerDnsSdMockTests.Expected;
        var endpoint = new IPEndPoint(DirectPeerDnsSdMockTests.SourceAddress, expected.Port);
        Assert.Equal(DirectPeerDnsSdMockTests.Browse(), DirectPeerDnsSdPacket.WriteBrowse());
        DirectPeerDnsSdMockTests.VerifyAnnouncement(Observe(DirectPeerDnsSdPacket.WriteAnnouncement(expected.Id, expected.Label, endpoint)));
        DirectPeerDnsSdMockTests.VerifyGoodbye(Observe(DirectPeerDnsSdPacket.WriteAnnouncement(expected.Id, expected.Label, endpoint, goodbye: true)));
        Assert.Throws<ArgumentException>(() => DirectPeerDnsSdPacket.WriteAnnouncement(Guid.Empty, expected.Label, endpoint));
        Assert.Throws<ArgumentException>(() => DirectPeerDnsSdPacket.WriteAnnouncement(expected.Id, "\n", endpoint));
    }

    private static DirectPeerDnsSdMockTests.Observation? Observe(byte[] packet) =>
        DirectPeerDnsSdPacket.TryReadAnnouncement(packet, DirectPeerDnsSdMockTests.SourceAddress, out var announcement)
            ? new(announcement.Id, announcement.Label, announcement.Port, announcement.Ttl)
            : null;
}
