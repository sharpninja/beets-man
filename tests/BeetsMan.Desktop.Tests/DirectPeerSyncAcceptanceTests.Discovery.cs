using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Binds discovery observations to the application index with a deterministic LAN fixture.</summary>
/// <remarks>2026-11-29: Exercise the application-side part of FR-PEERSYNC-001#ac-discovery after the TEST-PEERSYNC-001 mock gate.</remarks>
public sealed partial class DirectPeerSyncAcceptanceTests
{
    /// <summary>Checks duplicate labels, live revisions, expiry and replay after disablement in the application index.</summary>
    [Fact]
    public void DiscoveryIndex_MatchesObservableLifecycle()
    {
        var clock = new DiscoveryClock();
        var linuxIndex = new DirectPeerDiscoveryIndex(clock);
        var windowsIndex = new DirectPeerDiscoveryIndex(clock);
        Assert.False(linuxIndex.Read(enabled: false, preferenceRevision: 0).IsRunning);

        var linuxSession = linuxIndex.BeginSession();
        var windowsSession = windowsIndex.BeginSession();
        DirectPeerAdvertisement first = new(Windows, "Listening Room", "test-lan", WindowsAddress, 17842, 1, clock.GetUtcNow().AddSeconds(30));
        DirectPeerAdvertisement second = new(WindowsDuplicate, "Listening Room", "test-lan", "192.0.2.21", 17842, 1, clock.GetUtcNow().AddMinutes(1));
        DirectPeerAdvertisement linux = new(Linux, "Studio", "test-lan", "192.0.2.18", 17842, 1, clock.GetUtcNow().AddSeconds(30));
        Assert.True(linuxIndex.ApplySnapshot(linuxSession, 1, [first, second]));
        Assert.True(windowsIndex.ApplySnapshot(windowsSession, 1, [linux]));
        Assert.True(linuxIndex.Read(enabled: true, preferenceRevision: 1).IsRunning);
        var initial = ReadCandidates(linuxIndex);
        VerifyInitialCandidates(initial, ReadCandidates(windowsIndex));
        var prior = Assert.Single(linuxIndex.Read(true, 1).Candidates, candidate => candidate.Id == Windows);

        Assert.True(linuxIndex.ApplySnapshot(linuxSession, 2, [first with { Address = UpdatedAddress }, second]));
        Assert.IsType<Outcome<DirectPeerAdvertisement>.Conflict>(linuxIndex.Resolve(Windows, prior.Revision));
        Assert.False(linuxIndex.ApplySnapshot(linuxSession, 1, [first]));
        VerifyUpdatedCandidate(Assert.Single(ReadCandidates(linuxIndex), candidate => candidate.ObservationId == Windows));

        clock.Advance(TimeSpan.FromSeconds(30));
        VerifyExpiredCandidates(ReadCandidates(linuxIndex));
        Assert.IsType<Outcome<DirectPeerAdvertisement>.Invalid>(linuxIndex.Resolve(Windows, prior.Revision));

        linuxIndex.EndSession(linuxSession);
        Assert.False(linuxIndex.Read(enabled: false, preferenceRevision: 2).IsRunning);
        Assert.False(linuxIndex.ApplySnapshot(linuxSession, 3, [second]));
        var nextSession = linuxIndex.BeginSession();
        Assert.False(linuxIndex.ApplySnapshot(linuxSession, 4, [second]));
        Assert.Empty(linuxIndex.Read(enabled: true, preferenceRevision: 3).Candidates);
        Assert.True(linuxIndex.ApplySnapshot(nextSession, 1, [second]));
        linuxIndex.EndSession(linuxSession);
        Assert.Equal(WindowsDuplicate, Assert.Single(linuxIndex.Read(enabled: true, preferenceRevision: 3).Candidates).Id);
    }

    private static ImmutableArray<Candidate> ReadCandidates(DirectPeerDiscoveryIndex index) =>
        [.. index.Read(enabled: true, preferenceRevision: 1).Candidates.Select(candidate =>
        {
            var route = Assert.IsType<Outcome<DirectPeerAdvertisement>.Success>(index.Resolve(candidate.Id, candidate.Revision)).Value;
            return new Candidate(candidate.Id, candidate.DisplayName, route.Address, false);
        })];

    private sealed class DiscoveryClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 29, 18, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        internal void Advance(TimeSpan interval) => now = now.Add(interval);
    }
}
