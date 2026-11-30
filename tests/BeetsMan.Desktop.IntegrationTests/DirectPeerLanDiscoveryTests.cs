using System.Net;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exchanges advertisements on native IPv4 multicast sockets without a discovery daemon or catalog host.</summary>
/// <remarks>2026-11-29: Bind the TEST-PEERSYNC-001 lifecycle assertions to a real local link.</remarks>
[Trait("Category", "NetworkIntegration")]
public sealed class DirectPeerLanDiscoveryTests
{
    /// <summary>Discovers two peers with the same name, stops one, and rediscovers it under a fresh activation ID.</summary>
    [Fact]
    public async Task LocalLink_DiscoveryTracksDuplicateNamesGoodbyeAndRestart()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var clock = TimeProvider.System;
        var tag = $"LAN fixture {Guid.NewGuid():N}";
        var observer = new DirectPeerDiscoveryIndex(clock);
        var first = new DirectPeerDiscoveryIndex(clock);
        var second = new DirectPeerDiscoveryIndex(clock);
        var initial = observer.Read(enabled: false, preferenceRevision: 0);
        await using var a = DirectPeerLanDiscovery.Start($"{tag} A", 17841, observer, clock, NullLogger.Instance);
        await using var b = DirectPeerLanDiscovery.Start($"{tag} B", 17842, first, clock, NullLogger.Instance);
        await using var c = DirectPeerLanDiscovery.Start($"{tag} B", 17843, second, clock, NullLogger.Instance);

        var seenFromA = await WaitForAsync(observer, tag, [b.LocalObservationId, c.LocalObservationId], timeout.Token);
        Assert.All(seenFromA, candidate => Assert.Equal($"{tag} B", candidate.DisplayName));
        var seenFromB = await WaitForAsync(first, tag, [a.LocalObservationId, c.LocalObservationId], timeout.Token);
        var bCandidate = Assert.Single(seenFromA, candidate => candidate.Id == b.LocalObservationId);
        var resolved = observer.Resolve(bCandidate.Id, bCandidate.Revision);
        while (resolved is Outcome<DirectPeerAdvertisement>.Conflict { Code: "direct-peer-candidate-changed" })
        {
            // Windows may receive a second eligible interface before the first selection is used.
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
            bCandidate = Assert.Single(observer.Read(true, 1).Candidates, candidate => candidate.Id == b.LocalObservationId);
            resolved = observer.Resolve(bCandidate.Id, bCandidate.Revision);
        }
        var route = Assert.IsType<Outcome<DirectPeerAdvertisement>.Success>(resolved).Value;
        Assert.Equal(17842, route.Port);
        Assert.Equal(1, route.ProtocolMajor);
        Assert.True(IPAddress.TryParse(route.Address, out var address));
        Assert.False(IPAddress.IsLoopback(address));

        await b.DisposeAsync();
        var afterGoodbye = await WaitForAsync(observer, tag, [c.LocalObservationId], timeout.Token);
        var stopped = first.Read(enabled: true, preferenceRevision: 2);
        Assert.IsType<Outcome<DirectPeerAdvertisement>.Invalid>(observer.Resolve(bCandidate.Id, bCandidate.Revision));
        await using var bAgain = DirectPeerLanDiscovery.Start($"{tag} B", 17844, first, clock, NullLogger.Instance);
        var afterRestart = await WaitForAsync(observer, tag, [bAgain.LocalObservationId, c.LocalObservationId], timeout.Token);

        DirectPeerLanAssertions.Verify(new(!initial.IsRunning && initial.Candidates.IsEmpty, a.LocalObservationId, b.LocalObservationId,
            c.LocalObservationId, Ids(seenFromA), Ids(seenFromB), Ids(afterGoodbye), !stopped.IsRunning && stopped.Candidates.IsEmpty,
            bAgain.LocalObservationId, Ids(afterRestart)));
    }

    private static async Task<DirectPeerCandidate[]> WaitForAsync(DirectPeerDiscoveryIndex index, string tag, Guid[] expected,
        CancellationToken token)
    {
        try
        {
            while (true)
            {
                var observed = index.Read(enabled: true, preferenceRevision: 1).Candidates
                    .Where(candidate => candidate.DisplayName.StartsWith(tag, StringComparison.Ordinal)).ToArray();
                if (Ids(observed).Order().SequenceEqual(expected.Order()))
                    return observed;
                await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            var actual = index.Read(enabled: true, preferenceRevision: 1).Candidates
                .Where(candidate => candidate.DisplayName.StartsWith(tag, StringComparison.Ordinal)).ToArray();
            Assert.Equal(expected.Order(), Ids(actual).Order());
            throw;
        }
    }

    private static Guid[] Ids(DirectPeerCandidate[] candidates) => [.. candidates.Select(candidate => candidate.Id)];
}
