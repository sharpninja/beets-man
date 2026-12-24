using System.Net;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using Xunit;
using static BeetsMan.Testing.DirectPeerAddressChangeAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the address-replacement assertion to the production announcement receiver and agreement journal.</summary>
/// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-direct-discovery retains the selected identity and rejects its stale address.</remarks>
public sealed class DirectPeerAddressChangeIntegrationTests
{
    private const string DisplayName = "Listening Room";
    private const string ReplacementAddress = "192.0.2.23";
    private const int FixtureLink = 17;
    private static readonly Route Original = new(new("ddda6c46-711a-4a9e-b868-2d1a8dbe583d"), DisplayName, "192.0.2.18", 2);
    private static readonly Route Duplicate = new(new("692d08bb-4ac7-4d28-9291-cb55a73c91af"), DisplayName, "192.0.2.21", 3);

    /// <summary>Replaces only one live route using DNS-SD announcements handled by the production receive path.</summary>
    [Fact]
    public async Task LocalLinkSameIdentityAddressChangeRejectsStaleCandidate()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-discovery-revision-");
        try
        {
            var clock = TimeProvider.System;
            var discovery = new DirectPeerDiscoveryIndex(clock);
            var session = discovery.BeginSession();
            var receiver = new DirectPeerLanObservations(discovery, session, Guid.NewGuid(), clock);
            using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "desktop.db"), allowCreate: true);
            var agreements = new DirectPeerAgreementJournal(store, clock);

            Receive(receiver, Original.CandidateId, Original.Address, 17841, clock);
            Receive(receiver, Duplicate.CandidateId, Duplicate.Address, 17843, clock);
            var previous = Resolve(discovery, Original.CandidateId);
            var duplicateBefore = Resolve(discovery, Duplicate.CandidateId);

            Receive(receiver, Original.CandidateId, ReplacementAddress, 17841, clock);
            var rejected = Assert.IsType<Outcome<DirectPeerAdvertisement>.Conflict>(discovery.Resolve(Original.CandidateId, previous.Revision));
            var replacement = Resolve(discovery, Original.CandidateId);
            var duplicateAfter = Resolve(discovery, Duplicate.CandidateId);
            var active = Assert.IsType<Outcome<IReadOnlyList<DirectPeerAgreementState>>.Success>(await agreements.ListAsync(null, token)).Value;
            var state = discovery.Read(enabled: true, preferenceRevision: 1);

            Verify(new(previous, replacement, duplicateBefore, duplicateAfter, [.. state.Candidates.Select(item => item.Id)],
                rejected.Code, rejected.ActualRevision, active.Count), Original, Duplicate, ReplacementAddress);
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Passes a legitimate announcement and its observed source to the regular production observer.</summary>
    /// <param name="receiver">The observer that also receives eligible live socket packets.</param>
    /// <param name="id">The fixture's existing candidate identity.</param>
    /// <param name="address">The observed source address.</param>
    /// <param name="port">The fixture's advertised pairing port.</param>
    /// <param name="clock">The receipt clock shared with the discovery session.</param>
    private static void Receive(DirectPeerLanObservations receiver, Guid id, string address, ushort port, TimeProvider clock)
    {
        var source = IPAddress.Parse(address);
        var packet = DirectPeerDnsSdPacket.WriteAnnouncement(id, DisplayName, new(source, port));
        receiver.Receive(FixtureLink, source, packet, clock.GetUtcNow());
    }

    /// <summary>Resolves the current UI candidate through the production route and its published revision.</summary>
    /// <param name="discovery">The observer's current discovery index.</param>
    /// <param name="id">The exact saved candidate identity.</param>
    /// <returns>The address and selection revision independently observed in the production index.</returns>
    private static Route Resolve(DirectPeerDiscoveryIndex discovery, Guid id)
    {
        var candidate = Assert.Single(discovery.Read(enabled: true, preferenceRevision: 1).Candidates, item => item.Id == id);
        var route = Assert.IsType<Outcome<DirectPeerAdvertisement>.Success>(discovery.Resolve(id, candidate.Revision)).Value;
        return new(candidate.Id, candidate.DisplayName, route.Address, candidate.Revision);
    }
}
