using System.Buffers.Binary;
using System.Net;
using System.Text;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises DNS-SD wire assertions against independent announcement and browse fixtures.</summary>
/// <remarks>2026-11-29: Prove TEST-PEERSYNC-001 discovery assertions before implementing the local-link adapter.</remarks>
public sealed class DirectPeerDnsSdMockTests
{
    /// <summary>Checks the acceptance observations using an independent script of expected wire outcomes.</summary>
    [Fact]
    public void DiscoveryPackets_MatchContract()
    {
        var script = new Queue<Observation>([Expected, Expected with { Ttl = 0 }]);
        VerifyAnnouncement(script.Dequeue());
        VerifyGoodbye(script.Dequeue());
        Assert.Empty(script);
        VerifyRejections(_ => null);
        VerifyBrowse(acceptsBrowse: true, acceptsResponseAsBrowse: false);
    }

    /// <summary>Shows that a changed announcement, rejected packet or query behavior fails the corresponding assertion.</summary>
    [Theory]
    [InlineData("identity")]
    [InlineData("label")]
    [InlineData("endpoint")]
    [InlineData("TTL")]
    [InlineData("goodbye")]
    [InlineData("rejection")]
    [InlineData("browse")]
    [InlineData("response as browse")]
    public void DiscoveryAssertions_RejectWrongObservations(string defect)
    {
        Assert.ThrowsAny<XunitException>(() =>
        {
            switch (defect)
            {
                case "identity": VerifyAnnouncement(Expected with { Id = Guid.Empty }); break;
                case "label": VerifyAnnouncement(Expected with { Label = "Other room" }); break;
                case "endpoint": VerifyAnnouncement(Expected with { Port = 1 }); break;
                case "TTL": VerifyAnnouncement(Expected with { Ttl = uint.MaxValue }); break;
                case "goodbye": VerifyGoodbye(Expected); break;
                case "rejection": VerifyRejections(bytes => bytes[0] == 1 ? Expected : null); break;
                case "browse": VerifyBrowse(acceptsBrowse: false, acceptsResponseAsBrowse: false); break;
                case "response as browse": VerifyBrowse(acceptsBrowse: true, acceptsResponseAsBrowse: true); break;
                default: throw new ArgumentOutOfRangeException(nameof(defect));
            }
        });
    }

    internal static readonly Guid BrowseId = new("b786ddec-6dde-4176-9137-5d3cfc80724d");
    internal static readonly IPAddress SourceAddress = IPAddress.Parse("192.0.2.44");
    internal static readonly Observation Expected = new(BrowseId, "Listening room", 17842, 30);

    internal static void VerifyAnnouncement(Observation? observation) => Assert.Equal(Expected, observation);

    internal static void VerifyGoodbye(Observation? observation) => Assert.Equal(Expected with { Ttl = 0 }, observation);

    internal static void VerifyBrowse(bool acceptsBrowse, bool acceptsResponseAsBrowse)
    {
        Assert.True(acceptsBrowse);
        Assert.False(acceptsResponseAsBrowse);
    }

    internal static void VerifyRejections(Func<byte[], Observation?> observe)
    {
        Assert.Null(observe(Response(idHeader: 1)));
        Assert.Null(observe(Response(version: "2")));
        Assert.Null(observe(Response(address: IPAddress.Parse("192.0.2.99"))));
        Assert.Null(observe(Response(port: 0)));
        Assert.Null(observe(Response(labels: ["v=1", "label=Listening room", "library=private"])));
        Assert.Null(observe(Response(labels: ["v=1", "label=Listening room", "label=Changed"])));
        Assert.Null(observe(Response()[..^1]));
        Assert.Null(observe(Response(pointer: [0xc0, 0xff])));
    }

    internal static byte[] Browse() => Convert.FromHexString("000000000001000000000000095F62656574736D616E045F746370056C6F63616C00000C0001");

    internal static byte[] Response(uint ttl = 30, string version = "1", IPAddress? address = null, ushort port = 17842,
        string[]? labels = null, byte[]? pointer = null, byte idHeader = 0)
    {
        using var bytes = new MemoryStream();
        bytes.Write([idHeader, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 3]);
        bytes.Write(Browse().AsSpan(12, 22));
        var instance = Encoding.ASCII.GetBytes(BrowseId.ToString("N"));
        ushort instanceOffset = checked((ushort)(bytes.Position + 10));
        WriteRecord(bytes, 12, ttl, [(byte)instance.Length, .. instance, .. (pointer ?? [0xc0, 12])]);
        var instancePointer = new byte[] { 0xc0, (byte)instanceOffset };
        var host = Encoding.ASCII.GetBytes($"peer-{BrowseId:N}");
        var hostOffset = checked((byte)(bytes.Position + 18));
        bytes.Write(instancePointer);
        WriteRecord(bytes, 33, ttl, [0, 0, 0, 0, (byte)(port >> 8), (byte)port, (byte)host.Length, .. host, 5, .. "local"u8, 0]);
        bytes.Write(instancePointer);
        var txt = (labels ?? [$"v={version}", "label=Listening room"]).SelectMany(value =>
        {
            var encoded = Encoding.UTF8.GetBytes(value);
            return new byte[] { (byte)encoded.Length }.Concat(encoded);
        }).ToArray();
        WriteRecord(bytes, 16, ttl, txt);
        bytes.Write([0xc0, hostOffset]);
        WriteRecord(bytes, 1, ttl, (address ?? SourceAddress).GetAddressBytes());
        return bytes.ToArray();
    }

    private static void WriteRecord(Stream destination, ushort type, uint ttl, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(header, type);
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], type == 12 ? (ushort)1 : (ushort)0x8001);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], ttl);
        BinaryPrimitives.WriteUInt16BigEndian(header[8..], checked((ushort)data.Length));
        destination.Write(header);
        destination.Write(data);
    }

    internal sealed record Observation(Guid Id, string Label, ushort Port, uint Ttl);
}
