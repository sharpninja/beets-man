using System.Globalization;
using System.Net;
using System.Net.Sockets;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Bootstrap;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Owns the advertised TLS listener and multicast session for one opted-in workspace.</summary>
/// <remarks>2026-11-29: Bind a live pairing endpoint before publishing it for FR-PEERSYNC-001#ac-discovery and ac-mutual-agreement.</remarks>
/// <remarks>2026-11-30: Serve approved ranges on the existing listener for FR-PEERSYNC-001#ac-missing-audio.</remarks>
/// <remarks>2026-11-30: Drain the durable audio worker with discovery for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed partial class DirectPeerDesktopNetwork(string displayName, DirectPeerDiscoveryIndex index, DirectPeerIdentityService identities,
    DirectPeerAgreementJournal agreements, DirectPeerBaselineJournal baseline, DirectPeerRecordJournal records, DirectPeerAudioSource audio,
    TimeProvider clock, ILogger logger, DirectNativeBaselineSource? nativeSource = null, DirectNativeBaselineWorkspace? nativeBaseline = null,
    DirectNativeMediaSource? nativeMedia = null, DirectNativeMetadataReconciler? nativeEdits = null, DirectNativeMetadataKeepLocal? nativeResolutions = null)
    : IDirectPeerDiscoveryNetwork
{
    private const string ListenPortSetting = "BEETSMAN_DIRECT_SYNC_TCP_PORT";
    private const int SocketBacklog = 8;
    private const int MaximumIncomingSessions = 4;
    private static readonly TimeSpan IncomingDeadline = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DataSessionDeadline = TimeSpan.FromSeconds(30);
    private Activation? active;

    /// <inheritdoc />
    public async Task<Outcome<bool>> StartAsync(CancellationToken token)
    {
        if (active is not null && index.Read(true, 0).IsRunning)
            return new Outcome<bool>.Success(true);
        await StopAsync().ConfigureAwait(false);
        if (ReadListenPort(Environment.GetEnvironmentVariable(ListenPortSetting)) is not { } requestedPort)
        {
            logger.LogWarning("Direct peer discovery requires {ListenPortSetting} to be an unprivileged TCP port.", ListenPortSetting);
            return new Outcome<bool>.DependencyFailure("direct-peer-listen-port-invalid", false);
        }
        var opened = await identities.OpenAsync(token).ConfigureAwait(false);
        if (opened is not Outcome<DirectPeerIdentityLease>.Success acquired)
            return ForwardFailure<DirectPeerIdentityLease, bool>(opened);

        var listener = new TcpListener(IPAddress.Any, requestedPort);
        DirectPeerLanDiscovery? discovery = null;
        try
        {
            token.ThrowIfCancellationRequested();
            listener.Start(SocketBacklog);
            var port = checked((ushort)((IPEndPoint)listener.LocalEndpoint).Port);
            discovery = DirectPeerLanDiscovery.Start(displayName, port, index, clock, logger);
            active = new(listener, discovery, acquired.Value, agreements, baseline, records, audio, nativeSource, nativeMedia, nativeEdits, nativeResolutions, clock, logger,
                RunControlDispatchAsync, RunAudioDispatchAsync, RunNativeEditDispatchAsync);
            return new Outcome<bool>.Success(true);
        }
        catch (Exception failure) when (DesktopFaults.IsRecoverable(failure) && failure is not OperationCanceledException)
        {
            DesktopFaults.Report(logger, DesktopFaults.Background, failure);
            return new Outcome<bool>.DependencyFailure("direct-peer-network-unavailable", true);
        }
        finally
        {
            if (active is null)
            {
                listener.Stop();
                try
                {
                    if (discovery is not null)
                        await discovery.DisposeAsync().ConfigureAwait(false);
                }
                finally { acquired.Value.Dispose(); }
            }
        }
    }

    /// <summary>Resolves a desktop launch setting to a fixed unprivileged port or automatic allocation.</summary>
    /// <param name="setting">The raw launch value, or null when omitted.</param>
    /// <returns>Zero for automatic allocation, the configured port, or null for invalid input.</returns>
    /// <remarks>2026-11-30: Allow FR-PEERSYNC-001#ac-discovery to use a permanent, single-port firewall rule.</remarks>
    internal static int? ReadListenPort(string? setting)
    {
        if (string.IsNullOrEmpty(setting))
            return 0;
        return int.TryParse(setting, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1024 and <= 65535 ? port : null;
    }

    /// <inheritdoc />
    public async ValueTask StopAsync()
    {
        var current = active;
        active = null;
        if (current is not null)
            await current.DisposeAsync().ConfigureAwait(false);
    }

    private static Outcome<TResult> ForwardFailure<TSource, TResult>(Outcome<TSource> source) => source switch
    {
        Outcome<TSource>.Cancelled => new Outcome<TResult>.Cancelled(),
        Outcome<TSource>.Conflict conflict => new Outcome<TResult>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TSource>.Invalid invalid => new Outcome<TResult>.Invalid(invalid.Issues),
        Outcome<TSource>.DependencyFailure failure => new Outcome<TResult>.DependencyFailure(failure.Code, failure.Retryable),
        _ => throw new InvalidOperationException("Forward only an unsuccessful direct peer result.")
    };

    private sealed class Activation : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly DirectPeerLanDiscovery discovery;
        private readonly DirectPeerIdentityLease identity;
        private readonly DirectPeerAgreementJournal agreements;
        private readonly DirectPeerBaselineJournal baseline;
        private readonly DirectPeerRecordJournal records;
        private readonly DirectPeerAudioSource audio;
        private readonly DirectNativeBaselineSource? nativeSource;
        private readonly DirectNativeMediaSource? nativeMedia;
        private readonly DirectNativeMetadataReconciler? nativeEdits;
        private readonly DirectNativeMetadataKeepLocal? nativeResolutions;
        private readonly TimeProvider clock;
        private readonly ILogger logger;
        private readonly CancellationTokenSource stop = new();
        private readonly Task serving;
        private readonly Task delivering;
        private readonly Task receivingAudio;
        private readonly Task receivingNativeEdits;

        internal DirectPeerIdentityLease Identity => identity;

        internal Activation(TcpListener listener, DirectPeerLanDiscovery discovery, DirectPeerIdentityLease identity,
            DirectPeerAgreementJournal agreements, DirectPeerBaselineJournal baseline, DirectPeerRecordJournal records, DirectPeerAudioSource audio,
            DirectNativeBaselineSource? nativeSource, DirectNativeMediaSource? nativeMedia, DirectNativeMetadataReconciler? nativeEdits,
            DirectNativeMetadataKeepLocal? nativeResolutions, TimeProvider clock,
            ILogger logger, Func<DirectPeerIdentityLease, CancellationToken, Task> dispatch, Func<DirectPeerIdentityLease, CancellationToken, Task> receiveAudio,
            Func<DirectPeerIdentityLease, CancellationToken, Task> receiveNativeEdits)
        {
            this.listener = listener;
            this.discovery = discovery;
            this.identity = identity;
            this.agreements = agreements;
            this.baseline = baseline;
            this.records = records;
            this.audio = audio;
            this.nativeSource = nativeSource;
            this.nativeMedia = nativeMedia;
            this.nativeEdits = nativeEdits;
            this.nativeResolutions = nativeResolutions;
            this.clock = clock;
            this.logger = logger;
            serving = Task.Run(AcceptAsync);
            delivering = Task.Run(() => DesktopFaults.ObserveBackgroundAsync(() => dispatch(identity, stop.Token), logger, stop.Token));
            receivingAudio = Task.Run(() => DesktopFaults.ObserveBackgroundAsync(() => receiveAudio(identity, stop.Token), logger, stop.Token));
            receivingNativeEdits = Task.Run(() => DesktopFaults.ObserveBackgroundAsync(() => receiveNativeEdits(identity, stop.Token), logger, stop.Token));
        }

        private async Task AcceptAsync()
        {
            var token = stop.Token;
            var sessions = new Task[MaximumIncomingSessions];
            Array.Fill(sessions, Task.CompletedTask);
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                    var slot = Array.FindIndex(sessions, task => task.IsCompleted);
                    if (slot < 0)
                    {
                        client.Dispose();
                        continue;
                    }
                    // Observe the finished operation before releasing its slot.
                    await sessions[slot].ConfigureAwait(false);
                    sessions[slot] = ServeControlAsync(client, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (SocketException) when (token.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (DesktopFaults.IsRecoverable(error))
            {
                DesktopFaults.Report(logger, DesktopFaults.Background, error);
            }
            finally
            {
                // An exited listener must never leave its endpoint advertised.
                await stop.CancelAsync().ConfigureAwait(false);
                listener.Stop();
                await discovery.DisposeAsync().ConfigureAwait(false);
                await Task.WhenAll(sessions).ConfigureAwait(false);
            }
        }

        private async Task ServeControlAsync(TcpClient client, CancellationToken stopToken)
        {
            using (client)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                deadline.CancelAfter(IncomingDeadline);
                var token = deadline.Token;
                try
                {
                    if (client.Client.LocalEndPoint is not IPEndPoint local || client.Client.RemoteEndPoint is not IPEndPoint remote ||
                        !DirectPeerLanDiscovery.IsLocalRoute(local, remote))
                        return;

                    await using var channel = await DirectPeerControlChannel.AcceptAsync(client.GetStream(), identity.Certificate, default, clock, token)
                        .ConfigureAwait(false);
                    var session = await DirectPeerPairingSession.OpenAsync(channel, agreements, identity.Identity, expectedPeer: null, token)
                        .ConfigureAwait(false);
                    var first = await channel.ReadAsync(token).ConfigureAwait(false);
                    if (first is { Kind: DirectPeerControlKind.BaselinePull or DirectPeerControlKind.OperationsPull or DirectPeerControlKind.AudioDescribe
                        or DirectPeerControlKind.NativeBaselinePull or DirectPeerControlKind.NativeMediaManifestPull or DirectPeerControlKind.NativeMediaFileOpen
                        or DirectPeerControlKind.NativeEditPoll or DirectPeerControlKind.NativePlaylistPoll or DirectPeerControlKind.NativeRatingPoll
                        or DirectPeerControlKind.NativeResolutionOfferHeader or DirectPeerControlKind.NativeAppResolutionOfferHeader
                        or DirectPeerControlKind.NativeRatingResolutionOffer })
                    {
                        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                        transfer.CancelAfter(DataSessionDeadline);
                        try
                        {
                            if (first.Kind == DirectPeerControlKind.BaselinePull)
                                await session.ServeBaselineAsync(first, baseline, transfer.Token, stopToken).ConfigureAwait(false);
                            else if (first.Kind == DirectPeerControlKind.OperationsPull)
                                await session.ServeOperationsAsync(first, records, transfer.Token, stopToken).ConfigureAwait(false);
                            else if (first.Kind == DirectPeerControlKind.AudioDescribe)
                                await session.ServeAudioAsync(first, audio, transfer.Token).ConfigureAwait(false);
                            else if (first.Kind == DirectPeerControlKind.NativeBaselinePull && nativeSource is not null)
                                await session.ServeNativeBaselineAsync(first, nativeSource, transfer.Token, stopToken).ConfigureAwait(false);
                            else if (first.Kind == DirectPeerControlKind.NativeMediaManifestPull && nativeMedia is not null)
                                await session.ServeNativeMediaManifestAsync(first, nativeMedia, transfer.Token).ConfigureAwait(false);
                            else if (first.Kind == DirectPeerControlKind.NativeMediaFileOpen && nativeMedia is not null)
                                await session.ServeNativeMediaFileAsync(first, nativeMedia, transfer.Token).ConfigureAwait(false);
                            else if (first.Kind == DirectPeerControlKind.NativeEditPoll && nativeEdits is not null)
                                await session.ServeNativeEditAsync(first, nativeEdits, transfer.Token).ConfigureAwait(false);
                            else if (first.Kind == DirectPeerControlKind.NativePlaylistPoll && nativeEdits is not null)
                                await session.ServeNativePlaylistAsync(first, audio.Store, transfer.Token).ConfigureAwait(false);
                            else if (first.Kind == DirectPeerControlKind.NativeRatingPoll && nativeEdits is not null)
                                await session.ServeNativeRatingAsync(first, audio.Store, transfer.Token).ConfigureAwait(false);
                            else if (first.Kind == DirectPeerControlKind.NativeResolutionOfferHeader && nativeResolutions is not null)
                                await session.ServeNativeLocalResolutionAsync(first, nativeResolutions, transfer.Token).ConfigureAwait(false);
                            else if (first.Kind == DirectPeerControlKind.NativeAppResolutionOfferHeader && nativeEdits is not null)
                                await session.ServeNativeAppResolutionAsync(first, audio.Store, transfer.Token).ConfigureAwait(false);
                            else if (first.Kind == DirectPeerControlKind.NativeRatingResolutionOffer && nativeEdits is not null)
                                await session.ServeNativeRatingResolutionAsync(first, audio.Store, transfer.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (transfer.IsCancellationRequested) { }
                    }
                    else
                        await session.ReceiveDesktopMessageAsync(identity, clock, first, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception error) when (DesktopFaults.IsRecoverable(error))
                {
                    DesktopFaults.Report(logger, DesktopFaults.Background, error);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await stop.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(serving, delivering, receivingAudio, receivingNativeEdits).ConfigureAwait(false);
            }
            finally
            {
                stop.Dispose();
                identity.Dispose();
            }
        }
    }
}
