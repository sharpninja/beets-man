using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Bootstrap;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.PeerSync;

internal sealed partial class DirectPeerDesktopNetwork
{
    private static readonly TimeSpan ControlRetryInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CandidateTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Resends durable local controls while discovery is enabled, including after the peer changes its browse ID.</summary>
    /// <remarks>2026-11-29: Recover offline decisions and allow only pinned identities for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
    private async Task RunControlDispatchAsync(DirectPeerIdentityLease identity, CancellationToken token)
    {
        using var timer = new PeriodicTimer(ControlRetryInterval, clock);
        do
        {
            var available = index.Read(true, 0);
            if (!available.IsRunning || available.Candidates.IsEmpty)
                continue;
            var enlisted = await agreements.PendingControlsAsync(identity.Identity, token).ConfigureAwait(false);
            if (enlisted is Outcome<IReadOnlyList<DirectPeerPendingControl>>.Success pending)
                foreach (var control in pending.Value.OrderByDescending(item => item.Proof.Kind == DirectPeerProofKind.Revoke))
                    await DeliverControlAsync(identity, control, token).ConfigureAwait(false);
            var receiver = await baseline.PendingReceiversAsync(identity.Identity, token).ConfigureAwait(false);
            if (receiver is Outcome<IReadOnlyList<DirectPeerPendingBaseline>>.Success requests)
                foreach (var request in requests.Value)
                    await DeliverDataAsync(identity, request.Peer, (session, wire) => session.PullBaselineAsync(request.Pull, baseline, wire, token), token)
                        .ConfigureAwait(false);
            if (nativeBaseline is not null &&
                await nativeBaseline.ReadPendingAsync(identity.Identity, token).ConfigureAwait(false) is Outcome<IReadOnlyList<DirectNativeBaselineJob>>.Success native)
                foreach (var job in native.Value)
                    await DeliverDataAsync(identity, job.Source, (session, wire) => nativeBaseline.TransferAsync(session, job, wire, token), token)
                        .ConfigureAwait(false);
            var recordReceivers = await records.PendingReceivesAsync(identity.Identity, token).ConfigureAwait(false);
            if (recordReceivers is Outcome<IReadOnlyList<DirectPeerPendingRecords>>.Success streams)
                foreach (var stream in streams.Value)
                    await DeliverDataAsync(identity, stream.Peer, (session, wire) => session.PullOperationsAsync(stream.Pull, records, wire, token), token)
                        .ConfigureAwait(false);
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    /// <summary>Reopens a pending data stream through a route matching its remembered author.</summary>
    /// <remarks>2026-11-29: Resume catalog and record pulls for FR-PEERSYNC-001 without a configured host.</remarks>
    private async Task DeliverDataAsync(DirectPeerIdentityLease identity, DirectPeerPublicIdentity peer,
        Func<DirectPeerPairingSession, CancellationToken, Task> pull, CancellationToken token)
    {
        using var search = CancellationTokenSource.CreateLinkedTokenSource(token);
        search.CancelAfter(IncomingDeadline);
        foreach (var route in Routes())
        {
            if (search.IsCancellationRequested)
                return;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(search.Token);
            attempt.CancelAfter(CandidateTimeout);
            try
            {
                await WithPeerAsync(route, identity, peer, async (session, _) =>
                {
                    using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
                    transfer.CancelAfter(DataSessionDeadline);
                    await pull(session, transfer.Token).ConfigureAwait(false);
                    return true;
                }, attempt.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
            catch (Exception error) when (error is SocketException or IOException or AuthenticationException or InvalidDataException)
            {
                logger.LogDebug(error, "An opted-in route did not finish a direct peer data attempt.");
            }
            catch (Exception error) when (DesktopFaults.IsRecoverable(error))
            {
                DesktopFaults.Report(logger, DesktopFaults.Background, error);
            }
        }
    }

    private async Task DeliverControlAsync(DirectPeerIdentityLease identity, DirectPeerPendingControl control, CancellationToken token)
    {
        using var delivery = CancellationTokenSource.CreateLinkedTokenSource(token);
        delivery.CancelAfter(IncomingDeadline);
        foreach (var route in Routes())
        {
            if (delivery.IsCancellationRequested)
                return;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(delivery.Token);
            attempt.CancelAfter(CandidateTimeout);
            try
            {
                await WithPeerAsync(route, identity, control.Peer, async (session, cancellation) =>
                {
                    await session.PublishControlProofAsync(control, Guid.NewGuid(), cancellation).ConfigureAwait(false);
                    return await agreements.ConfirmControlAsync(control.ScopeId, identity.Identity, session.Peer, control.Proof, CancellationToken.None)
                        .ConfigureAwait(false);
                }, attempt.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
            catch (Exception error) when (error is SocketException or IOException or AuthenticationException or InvalidDataException)
            {
                logger.LogDebug(error, "An opted-in discovery route did not acknowledge a retained direct peer decision.");
            }
            catch (Exception error) when (DesktopFaults.IsRecoverable(error))
            {
                DesktopFaults.Report(logger, DesktopFaults.Background, error);
            }
        }
    }

    private IEnumerable<DirectPeerAdvertisement> Routes(Guid preferred = default)
    {
        var live = index.Read(true, 0);
        foreach (var candidate in live.Candidates.OrderByDescending(candidate => candidate.Id == preferred))
            if (index.Resolve(candidate.Id, candidate.Revision) is Outcome<DirectPeerAdvertisement>.Success route)
                yield return route.Value;
    }

    private async Task<T> WithPeerAsync<T>(DirectPeerAdvertisement route, DirectPeerIdentityLease identity, DirectPeerPublicIdentity? expected,
        Func<DirectPeerPairingSession, CancellationToken, Task<T>> exchange, CancellationToken token)
    {
        if (!IPAddress.TryParse(route.Address, out var remote) || DirectPeerLanDiscovery.OutboundAddress(route.InterfaceId, remote) is not { } local)
            throw new IOException("The direct peer route is no longer on the observed interface.");
        using var client = new TcpClient(new IPEndPoint(local, 0));
        await client.ConnectAsync(remote, route.Port, token).ConfigureAwait(false);
        await using var channel = await DirectPeerControlChannel.ConnectAsync(client.GetStream(), identity.Certificate,
            expected?.SubjectPublicKeyInfo ?? default, clock, token).ConfigureAwait(false);
        var session = await DirectPeerPairingSession.OpenAsync(channel, agreements, identity.Identity, expected, token).ConfigureAwait(false);
        return await exchange(session, token).ConfigureAwait(false);
    }
}
