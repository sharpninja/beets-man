using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Bootstrap;

public sealed partial class DesktopStartup
{
    /// <summary>Composes local discovery and consent alongside the existing workspace routes.</summary>
    /// <remarks>2026-11-29: Restore opt-in without requiring a registered host for FR-PEERSYNC-001#ac-discovery.</remarks>
    /// <remarks>2026-11-30: Reuse the scoped playback file authorization for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    /// <remarks>2026-11-30: Register local root approval and request admissions for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    private async Task<DirectPeerWorkspaceHandlers> RegisterDirectPeersAsync(RequestDispatcher.Builder routes,
        LiteDbDesktopPlaylistStore store, ISharedPlaybackCatalog playback, ILogger logger, CancellationToken token)
    {
        var clock = TimeProvider.System;
        var index = new DirectPeerDiscoveryIndex(clock);
        var identities = new DirectPeerIdentityService(store.StoreId, store, directPeerKeyVault, clock);
        var agreements = new DirectPeerAgreementJournal(store, clock);
        var baseline = new DirectPeerBaselineJournal(store, library);
        var records = new DirectPeerRecordJournal(store);
        var network = new DirectPeerDesktopNetwork(Environment.MachineName, index, identities, agreements, baseline, records, new(store, playback), clock, logger);
        var peers = new DirectPeerWorkspaceHandlers(store, network, index, identities, agreements, baseline, records, clock, store);
        try
        {
            peers.Register(routes);
            var restored = await peers.RestoreAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (restored is Outcome<DirectPeerDiscoveryState>.DependencyFailure failure)
                logger.LogWarning("Cannot restore direct peer discovery. Code {DependencyCode}.", failure.Code);
            return peers;
        }
        catch
        {
            await peers.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
