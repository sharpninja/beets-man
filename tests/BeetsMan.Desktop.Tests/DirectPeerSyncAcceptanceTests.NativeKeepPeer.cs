using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed partial class DirectPeerSyncAcceptanceTests
{
    /// <summary>Binds Keep Peer to authenticated Direct scopes and independent owner readback across a lost reply and store restart.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation commits one new owning effect before releasing a genuine original-author acknowledgment.</remarks>
    private static async Task VerifyDirectKeepPeerAsync(string path, Guid catalog, DirectNativeEditFrame incoming, PairingFixture peers,
        NativeMetadataOwner worker, DirectNativeMetadataReconciler sender, CancellationToken token)
    {
        var scope = incoming.Scope;
        var target = new DirectPeerCatalogTarget(scope.AgreementId, catalog);
        var app = Guid.NewGuid();
        var request = new RequestContext(Guid.NewGuid(), app) { DirectCatalog = target };
        var query = new GetDirectNativeMetadataConflicts(target);
        KeepDirectNativePeerMetadata command;
        var original = new NativeReplicaOperationKey(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId, incoming.Delivery.Key.OperationId);
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
        {
            var dispatcher = ComposeNativeConflictRoutes(store, worker, app, path);
            var held = Assert.Single(AcceptedMetadataOutcome(await dispatcher.QueryAsync(query, request, token)));
            Assert.IsType<Outcome<ImmutableArray<DirectNativeMetadataConflict>>.Invalid>(await dispatcher.QueryAsync(query,
                request with { OriginInstanceId = scope.RecipientInstanceId }, token));
            Assert.IsType<Outcome<ImmutableArray<DirectNativeMetadataConflict>>.Invalid>(await dispatcher.QueryAsync(query,
                request with { DirectCatalog = target with { LocalCatalogId = Guid.NewGuid() } }, token));
            command = new(target, held.Token);
            var changed = command with { Expected = held.Token with { HeldObservationDigest = new string('F', 64) } };
            var before = worker.Requests;
            Assert.IsType<Outcome<DirectNativeMetadataResolutionReceipt>.Conflict>(await dispatcher.SendAsync(changed, new(request, Guid.NewGuid()), token));
            Assert.Equal(before, worker.Requests);
            var local = worker.Current;
            worker.ReplaceWithCompeting(local with { Genre = "Newer external value" });
            var stale = Assert.IsType<Outcome<DirectNativeMetadataResolutionReceipt>.Conflict>(await dispatcher.SendAsync(command,
                new(request, Guid.NewGuid()), token));
            Assert.Equal("native-before-record-changed", stale.Code);
            Assert.Equal(1, worker.Applies);
            Assert.Equal("Newer external value", worker.Current.Genre);
            worker.ReplaceWithCompeting(local);
            worker.LoseReadbackAfterApplyCount = 2;
            var lost = Assert.IsType<Outcome<DirectNativeMetadataResolutionReceipt>.DependencyFailure>(await dispatcher.SendAsync(command,
                new(request, Guid.NewGuid()), token));
            Assert.Equal("lost-native-resolution-readback", lost.Code);
            Assert.Equal(2, worker.Applies);
            Assert.Equal("Another approved title", worker.Current.Title);
            var receiver = new DirectNativeMetadataReconciler(store, worker);
            Assert.Equal(1L, AcceptedMetadataOutcome(await receiver.ReadInboundPositionAsync(scope, peers.WindowsIdentity, peers.LinuxIdentity, token)));
            Assert.Null(AcceptedMetadataOutcome(await receiver.ReadInboundAcknowledgmentAsync(scope, 2, peers.WindowsIdentity, peers.LinuxIdentity, token)));
            Assert.Equal(NativeApplyState.Conflict, AcceptedMetadataOutcome(await store.ReadNativeApplyAsync(original, token))?.State);
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        var dispatcherAfterRestart = ComposeNativeConflictRoutes(reopened, worker, app, path);
        var receipt = AcceptedMetadataOutcome(await dispatcherAfterRestart.SendAsync(command, new(request, Guid.NewGuid()), token));
        Assert.Equal(new NativeReplicaOperationKey(scope.LibraryId, scope.AgreementId, scope.RecipientInstanceId, command.Expected.ConflictId),
            receipt.LocalResolutionOperation);
        Assert.Equal((original.OperationId, incoming.Delivery.Approval.ApprovedIntentDigest, 2L, 3L),
            (receipt.Acknowledgment.Acknowledgment.Key.OperationId, receipt.Acknowledgment.Acknowledgment.ApprovalDigest,
             receipt.Acknowledgment.Acknowledgment.Position, receipt.Acknowledgment.Acknowledgment.AcceptedNativeRevision));
        Assert.Empty(AcceptedMetadataOutcome(await dispatcherAfterRestart.QueryAsync(query, request, token)));
        Assert.Equal(2, worker.Applies);
        Assert.Equal("Composer", worker.Current.Fields.Single(field => field.Name == "composer").Value);
        var historical = AcceptedMetadataOutcome(await reopened.ReadNativeApplyAsync(original, token));
        Assert.Equal(NativeApplyState.Resolved, historical?.State);
        Assert.Equal(receipt.LocalResolutionOperation, historical?.ResolutionOperation);
        var applied = AcceptedMetadataOutcome(await reopened.ReadNativeApplyAsync(receipt.LocalResolutionOperation, token));
        Assert.Equal(NativeApplyState.Applied, applied?.State);
        Assert.Equal(receipt.LocalResolutionOperation, applied?.Verification?.Mutation.OwningOperation);
        var native = (INativeLibraryBindingStore)reopened;
        var owner = AcceptedMetadataOutcome(await native.ReadNativeEntityKeyAsync(scope.LibraryId, catalog, NativeEntityKind.Item,
            incoming.Delivery.Approval.Intent.StableEntityId, token));
        Assert.Equal(3, owner?.LastObservedRevision);

        var reads = worker.Requests;
        var reopenedReceiver = new DirectNativeMetadataReconciler(reopened, worker);
        Assert.Equal(receipt, AcceptedMetadataOutcome(await dispatcherAfterRestart.SendAsync(command, new(request, Guid.NewGuid()), token)));
        Assert.Equal(receipt.Acknowledgment, AcceptedMetadataOutcome(await reopenedReceiver.ReadInboundAcknowledgmentAsync(scope, 2,
            peers.WindowsIdentity, peers.LinuxIdentity, token)));
        Assert.Equal(receipt.Acknowledgment, AcceptedMetadataOutcome(await reopenedReceiver.ApplyInboundAsync(incoming,
            peers.WindowsIdentity, peers.LinuxIdentity, token)));
        Assert.Equal(reads, worker.Requests);
        Assert.True(AcceptedMetadataOutcome(await sender.AcknowledgeOutboundAsync(receipt.Acknowledgment, peers.LinuxIdentity, peers.WindowsIdentity, token)));
    }

    private static IRequestDispatcher ComposeNativeConflictRoutes(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker, Guid app, string path)
    {
        var routes = new RequestDispatcher.Builder();
        var identities = new DirectPeerIdentityService(store.StoreId, store, new UnavailableConflictSigningKey(), NativeFixtureClock.Instance);
        new DesktopDirectNativeConflictRoutes(app, identities, new(store), new(new DirectNativeMetadataKeepPeer(store, worker))).Register(routes);
        return new DirectPeerCatalogDispatcher(routes.Build(), store, app, Path.GetDirectoryName(path)!);
    }

    private sealed class UnavailableConflictSigningKey : IDirectPeerKeyVault
    {
        public Task<ECDsa?> OpenAsync(string keyReference, bool canCreate, CancellationToken token) =>
            throw new InvalidOperationException("The local reviewed conflict must use the already remembered public identity.");
    }
}
