using System.Globalization;
using System.Net;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Maintains the discovery snapshot for datagrams admitted on the current local link.</summary>
/// <remarks>2026-12-06: Isolate the observation and replacement logic for FR-LIBRARYREPLICA-001#ac-direct-discovery.</remarks>
internal sealed class DirectPeerLanObservations(DirectPeerDiscoveryIndex index, long session, Guid localObservationId, TimeProvider clock)
{
    private const int MaximumObservations = 256;
    private readonly Dictionary<(Guid Id, int Link), DirectPeerAdvertisement> observations = [];
    private long sequence;

    /// <summary>Applies a received announcement to the observation for the same identity and local link.</summary>
    /// <param name="interfaceIndex">The eligible local link on which the datagram arrived.</param>
    /// <param name="source">The source address observed by the receiving socket.</param>
    /// <param name="bytes">The received announcement bytes.</param>
    /// <param name="now">The receipt time used to calculate the advertised lease.</param>
    internal void Receive(int interfaceIndex, IPAddress source, ReadOnlySpan<byte> bytes, DateTimeOffset now)
    {
        if (!DirectPeerDnsSdPacket.TryReadAnnouncement(bytes, source, out var announcement) || announcement.Id == localObservationId)
            return;

        var key = (announcement.Id, interfaceIndex);
        var address = source.ToString();
        var previous = observations.GetValueOrDefault(key);
        if (announcement.Ttl == 0)
        {
            var expiry = now.AddSeconds(1);
            if (previous is not null && string.Equals(previous.Address, address, StringComparison.Ordinal) && previous.Port == announcement.Port)
            {
                observations[key] = previous with { ExpiresAtUtc = previous.ExpiresAtUtc <= expiry ? previous.ExpiresAtUtc : expiry };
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

    /// <summary>Removes only observations associated with a link that has disappeared or changed.</summary>
    /// <param name="interfaceIndex">The departing interface index.</param>
    internal void RemoveLink(int interfaceIndex)
    {
        foreach (var key in observations.Keys.Where(key => key.Link == interfaceIndex).ToArray())
            observations.Remove(key);
        Publish();
    }

    /// <summary>Publishes remaining observations when at least one lease expires.</summary>
    internal void RemoveExpired()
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
}
