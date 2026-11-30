using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using BeetsMan.Desktop.Application.PeerSync;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Advertises and browses a Beets Man peer endpoint only while a desktop discovery session is active.</summary>
/// <remarks>2026-11-29: Feed link-scoped, non-authoritative observations to FR-PEERSYNC-001#ac-discovery.</remarks>
internal sealed partial class DirectPeerLanDiscovery : IAsyncDisposable
{
    private const int DiscoveryPort = 5353;
    private const int MaximumObservations = 256;
    private static readonly IPAddress MulticastGroup = IPAddress.Parse("224.0.0.251");
    private static readonly IPEndPoint MulticastEndpoint = new(MulticastGroup, DiscoveryPort);
    private static readonly IPEndPoint AnySender = new(IPAddress.Any, 0);
    private static readonly byte[] BrowsePacket = DirectPeerDnsSdPacket.WriteBrowse();
    private readonly Socket socket;
    private readonly DirectPeerDiscoveryIndex index;
    private readonly TimeProvider clock;
    private readonly ILogger logger;
    private readonly string displayName;
    private readonly ushort peerPort;
    private readonly long session;
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<int, Link> links = [];
    private readonly Dictionary<(Guid Id, int Link), DirectPeerAdvertisement> observations = [];
    private readonly Task worker;
    private long sequence;
    private int stopping;

    private DirectPeerLanDiscovery(Socket socket, Guid observationId, string displayName, ushort peerPort,
        DirectPeerDiscoveryIndex index, TimeProvider clock, ILogger logger)
    {
        this.socket = socket;
        this.displayName = displayName;
        this.peerPort = peerPort;
        this.index = index;
        this.clock = clock;
        this.logger = logger;
        LocalObservationId = observationId;
        session = index.BeginSession();
        worker = Task.Run(RunAsync);
    }

    /// <summary>Identifies this activation's advertisement without exposing the saved signing identity.</summary>
    internal Guid LocalObservationId { get; }

    /// <summary>Opens the multicast listener for an already-bound local peer endpoint.</summary>
    /// <exception cref="SocketException">The multicast socket cannot be opened.</exception>
    /// <exception cref="ArgumentException">The display label or port is invalid.</exception>
    internal static DirectPeerLanDiscovery Start(string displayName, ushort peerPort, DirectPeerDiscoveryIndex index,
        TimeProvider clock, ILogger logger)
    {
        var id = Guid.NewGuid();
        // Validate the caller's label and endpoint before opening a socket or changing the discovery index.
        _ = DirectPeerDnsSdPacket.WriteAnnouncement(id, displayName, new(IPAddress.Loopback, peerPort));
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ExclusiveAddressUse = false;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            socket.MulticastLoopback = true;
            socket.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            return new(socket, id, displayName, peerPort, index, clock, logger);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Stops browsing, sends goodbyes on joined links and clears the discovery index.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0)
        {
            await worker.ConfigureAwait(false);
            return;
        }

        try
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await worker.ConfigureAwait(false);
        }
        finally
        {
            stop.Dispose();
        }
    }

    private async Task RunAsync()
    {
        var token = stop.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        // A UDP datagram fits here even on platforms that throw on a truncated receive.
        var buffer = new byte[ushort.MaxValue];
        Task<SocketReceiveMessageFromResult>? receive = null;
        Task<bool>? tick = null;
        try
        {
            RefreshLinks();
            receive = socket.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, AnySender, token).AsTask();
            tick = timer.WaitForNextTickAsync(token).AsTask();
            var second = 0;
            while (!token.IsCancellationRequested)
            {
                if (await Task.WhenAny(tick, receive).ConfigureAwait(false) == tick)
                {
                    if (!await tick.ConfigureAwait(false))
                        break;

                    second++;
                    if (second % 3 == 0)
                        RefreshLinks();
                    if (second == 1 || second % 10 == 0)
                        foreach (var (interfaceIndex, link) in links)
                            Announce(interfaceIndex, link, goodbye: false);

                    RemoveExpired();
                    tick = timer.WaitForNextTickAsync(token).AsTask();
                }
                else
                {
                    var packet = await receive.ConfigureAwait(false);
                    Observe(packet, buffer.AsSpan(0, packet.ReceivedBytes));
                    receive = socket.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, AnySender, token).AsTask();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            LogStopped(logger, error);
        }
        finally
        {
            foreach (var (interfaceIndex, link) in links)
                Announce(interfaceIndex, link, goodbye: true);
            socket.Dispose();
            index.EndSession(session);
            timer.Dispose();
            await ObserveShutdownAsync(receive, token).ConfigureAwait(false);
            await ObserveShutdownAsync(tick, token).ConfigureAwait(false);
        }
    }

    private static async Task ObserveShutdownAsync(Task? pending, CancellationToken token)
    {
        if (pending is null)
            return;
        try { await pending.ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private void Observe(SocketReceiveMessageFromResult packet, ReadOnlySpan<byte> bytes)
    {
        var interfaceIndex = packet.PacketInformation.Interface;
        if (bytes.Length > DirectPeerDnsSdPacket.MaximumLength ||
            !MulticastGroup.Equals(packet.PacketInformation.Address) ||
            packet.RemoteEndPoint is not IPEndPoint { Port: DiscoveryPort } sender ||
            !links.TryGetValue(interfaceIndex, out var link) || !IsLinkAddress(sender.Address, link.Address, link.PrefixLength))
            return;

        var now = clock.GetUtcNow();
        if (DirectPeerDnsSdPacket.IsBrowse(bytes))
        {
            if (now >= link.NextReply)
            {
                link.NextReply = now.AddSeconds(1);
                Announce(interfaceIndex, link, goodbye: false);
            }
            return;
        }

        if (!DirectPeerDnsSdPacket.TryReadAnnouncement(bytes, sender.Address, out var announcement) || announcement.Id == LocalObservationId)
            return;

        var key = (announcement.Id, interfaceIndex);
        var address = sender.Address.ToString();
        var previous = observations.GetValueOrDefault(key);
        if (announcement.Ttl == 0)
        {
            if (previous is not null && string.Equals(previous.Address, address, StringComparison.Ordinal) && previous.Port == announcement.Port)
            {
                observations[key] = previous with { ExpiresAtUtc = previous.ExpiresAtUtc <= now.AddSeconds(1) ? previous.ExpiresAtUtc : now.AddSeconds(1) };
                Publish();
            }
            return;
        }

        if (previous is null && observations.Count >= MaximumObservations)
            return;

        observations[key] = new(announcement.Id, announcement.Label, interfaceIndex.ToString(CultureInfo.InvariantCulture),
            address, announcement.Port, 1, now.AddSeconds(announcement.Ttl));
        Publish();
    }

    private void RefreshLinks()
    {
        Dictionary<int, Link> active;
        try { active = ReadLinks(); }
        catch (NetworkInformationException error)
        {
            LogEnumerationFailure(logger, error);
            return;
        }

        foreach (var (interfaceIndex, link) in links.ToArray())
        {
            if (active.TryGetValue(interfaceIndex, out var current) && link.Address.Equals(current.Address) && link.PrefixLength == current.PrefixLength)
                continue;
            Announce(interfaceIndex, link, goodbye: true);
            ChangeMembership(interfaceIndex, link, SocketOptionName.DropMembership);
            links.Remove(interfaceIndex);
            foreach (var key in observations.Keys.Where(key => key.Link == interfaceIndex).ToArray())
                observations.Remove(key);
            Publish();
        }

        foreach (var (interfaceIndex, link) in active)
        {
            if (links.ContainsKey(interfaceIndex) || !ChangeMembership(interfaceIndex, link, SocketOptionName.AddMembership))
                continue;
            links.Add(interfaceIndex, link);
            Announce(interfaceIndex, link, goodbye: false);
            Send(interfaceIndex, link, BrowsePacket);
        }
    }

    private static Dictionary<int, Link> ReadLinks()
    {
        Dictionary<int, Link> available = [];
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!adapter.SupportsMulticast || adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp ||
                !adapter.Supports(NetworkInterfaceComponent.IPv4))
                continue;

            var properties = adapter.GetIPProperties();
            var interfaceIndex = properties.GetIPv4Properties()?.Index;
            var route = properties.UnicastAddresses.FirstOrDefault(address =>
                address.Address.AddressFamily == AddressFamily.InterNetwork && address.PrefixLength is > 0 and <= 32);
            if (interfaceIndex is > 0 && route is not null && IsLinkAddress(route.Address, route.Address, route.PrefixLength))
                available.TryAdd(interfaceIndex.Value, new(route.Address, route.PrefixLength));
        }
        return available;
    }

    /// <summary>Checks that a TCP connection came through an eligible local interface from that interface's subnet.</summary>
    /// <remarks>2026-11-29: Apply the FR-PEERSYNC-001#ac-discovery link boundary to the advertised listener.</remarks>
    internal static bool IsLocalRoute(IPEndPoint local, IPEndPoint remote) => ReadLinks().Values.Any(link =>
        link.Address.Equals(local.Address) && IsLinkAddress(remote.Address, link.Address, link.PrefixLength));

    /// <summary>Resolves a candidate's outgoing socket only on the live interface that observed it.</summary>
    internal static IPAddress? OutboundAddress(string interfaceId, IPAddress remote) =>
        int.TryParse(interfaceId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
        ReadLinks().TryGetValue(id, out var link) && IsLinkAddress(remote, link.Address, link.PrefixLength) ? link.Address : null;

    private bool ChangeMembership(int interfaceIndex, Link link, SocketOptionName operation)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.IP, operation, new MulticastOption(MulticastGroup, link.Address));
            return true;
        }
        catch (SocketException error)
        {
            LogInterfaceFailure(logger, interfaceIndex, error);
            return false;
        }
    }

    private void Announce(int interfaceIndex, Link link, bool goodbye) => Send(interfaceIndex, link,
        DirectPeerDnsSdPacket.WriteAnnouncement(LocalObservationId, displayName, new(link.Address, peerPort), goodbye));

    private void Send(int interfaceIndex, Link link, byte[] packet)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, link.Address.GetAddressBytes());
            socket.SendTo(packet, MulticastEndpoint);
        }
        catch (SocketException error)
        {
            LogInterfaceFailure(logger, interfaceIndex, error);
        }
    }

    private void RemoveExpired()
    {
        var now = clock.GetUtcNow();
        var expired = observations.Where(entry => entry.Value.ExpiresAtUtc <= now).Select(entry => entry.Key).ToArray();
        foreach (var key in expired)
            observations.Remove(key);
        if (expired.Length > 0)
            Publish();
    }

    private void Publish()
    {
        var now = clock.GetUtcNow();
        var current = observations.Where(entry => entry.Value.ExpiresAtUtc > now)
            .OrderBy(entry => entry.Key.Link).DistinctBy(entry => entry.Key.Id).Select(entry => entry.Value);
        index.ApplySnapshot(session, ++sequence, [.. current]);
    }

    private static bool IsLinkAddress(IPAddress source, IPAddress local, int prefixLength)
    {
        var bytes = source.GetAddressBytes();
        if (bytes.Length != 4 || bytes[0] is 0 or 127 or >= 224)
            return false;

        var address = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var mask = uint.MaxValue << (32 - prefixLength);
        var host = address & ~mask;
        return (address & mask) == (BinaryPrimitives.ReadUInt32BigEndian(local.GetAddressBytes()) & mask) &&
            (prefixLength >= 31 || (host != 0 && host != ~mask));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Direct peer multicast failed on interface {InterfaceIndex}.")]
    private static partial void LogInterfaceFailure(ILogger logger, int interfaceIndex, Exception error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Direct peer multicast could not enumerate network interfaces.")]
    private static partial void LogEnumerationFailure(ILogger logger, Exception error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Direct peer multicast discovery stopped unexpectedly.")]
    private static partial void LogStopped(ILogger logger, Exception error);

    private sealed record Link(IPAddress Address, int PrefixLength)
    {
        internal DateTimeOffset NextReply { get; set; }
    }
}
