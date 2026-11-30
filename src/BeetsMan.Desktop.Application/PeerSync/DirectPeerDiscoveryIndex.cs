using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Records untrusted endpoint metadata supplied by the current LAN discovery session.</summary>
/// <remarks>2026-11-29: Keep browse candidates and agreement authority separate for FR-PEERSYNC-001#ac-discovery.</remarks>
public sealed record DirectPeerAdvertisement(Guid CandidateId, string DisplayName, string InterfaceId, string Address, int Port,
    int ProtocolMajor, DateTimeOffset ExpiresAtUtc);

/// <summary>Indexes the current discovery observations and resolves only the candidate revision the user selected.</summary>
/// <remarks>2026-11-29: Handle duplicate names, replacement endpoints, expiry and disablement for FR-PEERSYNC-001#ac-discovery.</remarks>
public sealed class DirectPeerDiscoveryIndex(TimeProvider clock)
{
    private readonly object gate = new();
    private Dictionary<Guid, Entry> candidates = [];
    private long session;
    private long sequence;
    private long revision;
    private bool running;

    /// <summary>Starts a fresh discovery session and invalidates observations from an earlier session.</summary>
    public long BeginSession()
    {
        lock (gate)
        {
            revision++;
            sequence = 0;
            candidates.Clear();
            running = true;
            return ++session;
        }
    }

    /// <summary>Stops the indicated session and clears its current observations.</summary>
    public void EndSession(long currentSession)
    {
        lock (gate)
        {
            if (!running || currentSession != session)
                return;
            candidates.Clear();
            running = false;
            revision++;
        }
    }

    /// <summary>Replaces the discovery snapshot while retaining the original revision of unchanged endpoints.</summary>
    public bool ApplySnapshot(long currentSession, long observationSequence, ImmutableArray<DirectPeerAdvertisement> observations)
    {
        lock (gate)
        {
            if (!running || currentSession != session || observationSequence <= sequence || observations.IsDefault)
                return false;

            var now = clock.GetUtcNow();
            var replacement = new Dictionary<Guid, Entry>();
            var nextRevision = revision + 1;
            foreach (var observation in observations)
            {
                if (observation.CandidateId == Guid.Empty || observation.ExpiresAtUtc <= now || observation.ProtocolMajor != 1 ||
                    observation.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(observation.DisplayName) ||
                    string.IsNullOrWhiteSpace(observation.InterfaceId) || string.IsNullOrWhiteSpace(observation.Address))
                    continue;

                var previous = candidates.GetValueOrDefault(observation.CandidateId);
                var unchanged = previous is not null && previous.Advertisement.ExpiresAtUtc > now &&
                    previous.Advertisement with { ExpiresAtUtc = observation.ExpiresAtUtc } == observation;
                if (!replacement.TryAdd(observation.CandidateId, new(observation, unchanged ? previous!.Revision : nextRevision)))
                    return false;
            }

            candidates = replacement;
            sequence = observationSequence;
            revision = nextRevision;
            return true;
        }
    }

    /// <summary>Projects discovery status without exposing route details or authorizing any peer data.</summary>
    public DirectPeerDiscoveryState Read(bool enabled, long preferenceRevision)
    {
        lock (gate)
        {
            ExpireObservations();
            var current = candidates.Values
                .OrderBy(entry => entry.Advertisement.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.Advertisement.CandidateId)
                .Select(entry => new DirectPeerCandidate(entry.Advertisement.CandidateId, entry.Advertisement.DisplayName,
                    entry.Revision, entry.Advertisement.ExpiresAtUtc));
            return new(enabled, enabled && running, preferenceRevision, revision, enabled ? [.. current] : []);
        }
    }

    /// <summary>Returns an untrusted route for pairing after checking the selected candidate is still current.</summary>
    public Outcome<DirectPeerAdvertisement> Resolve(Guid candidateId, long expectedRevision)
    {
        lock (gate)
        {
            ExpireObservations();
            if (!candidates.TryGetValue(candidateId, out var selected))
                return new Outcome<DirectPeerAdvertisement>.Invalid([new("direct-peer-candidate-unavailable", "CandidateId")]);
            if (expectedRevision != selected.Revision)
                return new Outcome<DirectPeerAdvertisement>.Conflict("direct-peer-candidate-changed", selected.Revision);
            return new Outcome<DirectPeerAdvertisement>.Success(selected.Advertisement);
        }
    }

    private void ExpireObservations()
    {
        var now = clock.GetUtcNow();
        var expired = candidates.Values.Where(entry => entry.Advertisement.ExpiresAtUtc <= now).ToArray();
        foreach (var entry in expired)
            candidates.Remove(entry.Advertisement.CandidateId);
        if (expired.Length > 0)
            revision++;
    }

    private sealed record Entry(DirectPeerAdvertisement Advertisement, long Revision);
}
