using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Native;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Bootstrap;

public sealed partial class DesktopStartup
{
    /// <summary>Composes local discovery and consent alongside the existing workspace routes.</summary>
    /// <remarks>2026-11-29: Restore opt-in without requiring a registered host for FR-PEERSYNC-001#ac-discovery.</remarks>
    /// <remarks>2026-11-30: Reuse the scoped playback file authorization for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    /// <remarks>2026-11-30: Register local root approval and request admissions for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    private async Task<DirectPeerWorkspaceHandlers> RegisterDirectPeersAsync(RequestDispatcher.Builder routes,
        LiteDbDesktopPlaylistStore store, ISharedPlaybackCatalog playback, DirectNativeCatalogViews catalogViews, BootstrapSettings settings,
        ILogger logger, CancellationToken token)
    {
        var clock = TimeProvider.System;
        var index = new DirectPeerDiscoveryIndex(clock);
        var identities = new DirectPeerIdentityService(store.StoreId, store, directPeerKeyVault, clock);
        var agreements = new DirectPeerAgreementJournal(store, clock);
        var baseline = new DirectPeerBaselineJournal(store, library);
        var records = new DirectPeerRecordJournal(store);
        var privateRoot = Path.Combine(Path.GetDirectoryName(settings.DatabasePath)!, "native-replicas");
        var worker = nativeWorker;
        var sourceRoot = Path.Combine(privateRoot, "source");
        var nativeSource = new DirectNativeBaselineSource(store, store, new(store, worker), sourceRoot);
        var nativeMedia = new DirectNativeMediaSource(store, sourceRoot);
        var nativeBaseline = new DirectNativeBaselineWorkspace(store, new(store, worker), Path.Combine(privateRoot, "receiving"));
        var keepLocal = new DirectNativeMetadataKeepLocal(store, worker);
        var nativeEdits = new DirectNativeMetadataReconciler(store, worker);
        var network = new DirectPeerDesktopNetwork(Environment.MachineName, index, identities, agreements, baseline, records, new(store, playback),
            clock, logger, nativeSource, nativeBaseline, nativeMedia, nativeEdits, keepLocal);
        var peers = new DirectPeerWorkspaceHandlers(store, network, index, identities, agreements, baseline, records, clock, store, nativeBaseline);
        try
        {
            peers.Register(routes);
            new DesktopDirectNativeConflictRoutes(origin, identities, new(store), new(new DirectNativeMetadataKeepPeer(store, worker)),
                keepLocal, store, catalogViews).Register(routes);
            await DesktopFaults.ObserveBackgroundAsync(() => NativeReplicaTrackTags.ResumePendingAsync(store, worker, origin, logger, token),
                logger, token).ConfigureAwait(false);
            await DesktopFaults.ObserveBackgroundAsync(async () =>
            {
                var pending = await store.ReadPendingRemovalScopesAsync(library, origin, token).ConfigureAwait(false);
                if (pending is not Outcome<ImmutableArray<LibraryBatchScope>>.Success { Value: var scopes })
                    return;
                var audio = new NativeLocalAudioFileOwner();
                foreach (var scope in scopes)
                    await NativeReplicaRemoval.ResumePendingAsync(store, store, worker, audio, scope, logger, token).ConfigureAwait(false);
            }, logger, token).ConfigureAwait(false);
            await DesktopFaults.ObserveBackgroundAsync(async () =>
            {
                if (await identities.ReadRememberedAsync(token).ConfigureAwait(false) is not
                    Outcome<DirectPeerIdentityRecord?>.Success { Value.Identity: { } publicIdentity } ||
                    await nativeEdits.ReadPendingScopesAsync(publicIdentity, token).ConfigureAwait(false) is not
                        Outcome<IReadOnlyList<DirectNativeEditPeerWork>>.Success { Value: var scopes })
                    return;
                foreach (var work in scopes)
                    await nativeEdits.ResumePreparedInboundAsync(work, publicIdentity, token).ConfigureAwait(false);
            }, logger, token).ConfigureAwait(false);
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
