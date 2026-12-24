using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed partial class DirectPeerSyncAcceptanceTests
{
    /// <summary>Reopens the actual held Direct native journal and checks exact values without advancing its cursor.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation binds compare, defer, and guarded choice review to the original owner.</remarks>
    private static async Task VerifyRetainedNativeConflictAsync(string path, Guid catalog, DirectNativeEditScope scope, Guid stableTrack,
        PairingFixture peers, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        var dispatcher = new DirectNativeMetadataConflictHandlers(store).Register(new RequestDispatcher.Builder()).Build();
        var target = new DirectPeerCatalogTarget(scope.AgreementId, catalog);
        var request = new RequestContext(Guid.NewGuid(), scope.RecipientInstanceId);
        var query = new GetDirectNativeMetadataConflicts(target);
        var held = Assert.Single(AcceptedMetadataOutcome(await dispatcher.QueryAsync(query, request, token)));
        Assert.Equal((stableTrack, NativeEntityKind.Item, scope, catalog, 1L, 2L, true), (held.StableEntityId, held.Kind, held.Token.Scope,
            held.Token.LocalCatalogId, held.ThroughPosition, held.Token.IncomingPosition, held.HasActiveConsent));
        Assert.Equal("Reviewed title", held.Local?.Title);
        Assert.Equal("Another approved title", Assert.IsType<NativeEntityRecord>(held.Peer).Title);
        Assert.Equal("Local competing composer", held.Local?.Fields.Single(field => field.Name == "composer").Value);
        Assert.Equal("Composer", held.Peer.Fields.Single(field => field.Name == "composer").Value);
        Assert.Equal("Composer", held.Base?.Fields.Single(field => field.Name == "composer").Value);
        Assert.IsType<Outcome<ImmutableArray<DirectNativeMetadataConflict>>.Invalid>(await dispatcher.QueryAsync(query,
            request with { OriginInstanceId = scope.AuthorInstanceId }, token));
        Assert.IsType<Outcome<ImmutableArray<DirectNativeMetadataConflict>>.Invalid>(await dispatcher.QueryAsync(
            new GetDirectNativeMetadataConflicts(target with { LocalCatalogId = Guid.NewGuid() }), request, token));

        var choice = new ReviewDirectNativeMetadataResolution(target, held.Token, DirectNativeMetadataChoice.KeepLocal);
        var local = AcceptedMetadataOutcome(await dispatcher.QueryAsync(choice, request, token));
        var peer = AcceptedMetadataOutcome(await dispatcher.QueryAsync(choice with { Choice = DirectNativeMetadataChoice.KeepPeer }, request, token));
        Assert.Equal("Local competing composer", local.SelectedValue?.Fields.Single(field => field.Name == "composer").Value);
        Assert.Equal("Another approved title", peer.SelectedValue?.Title);
        var stale = Assert.IsType<Outcome<DirectNativeMetadataResolutionReview>.Conflict>(await dispatcher.QueryAsync(choice with
        {
            Expected = held.Token with { HeldObservationDigest = new string('F', 64) }
        }, request, token));
        Assert.Equal("direct-native-conflict-review-stale", stale.Code);
        var deferred = Assert.Single(AcceptedMetadataOutcome(await dispatcher.QueryAsync(query, request, token)));
        Assert.Equal((held.Token, held.ThroughPosition), (deferred.Token, deferred.ThroughPosition));

        var owner = (INativeLibraryBindingStore)store;
        var binding = Assert.IsType<NativeLibraryBinding>(AcceptedMetadataOutcome(await owner.ReadNativeLibraryBindingAsync(catalog, token)));
        var mapping = Assert.IsType<NativeEntityKey>(AcceptedMetadataOutcome(await owner.ReadNativeEntityKeyAsync(scope.LibraryId, catalog,
            NativeEntityKind.Item, stableTrack, token)));
        var advanced = mapping.LastObservedRevision + 1;
        AcceptedMetadataOutcome(await owner.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision,
            [new(mapping with { LastObservedRevision = advanced }, mapping.LastObservedRevision)], token));
        var changed = Assert.IsType<Outcome<DirectNativeMetadataResolutionReview>.Conflict>(await dispatcher.QueryAsync(choice, request, token));
        Assert.Equal(("direct-native-conflict-version-changed", (long?)advanced), (changed.Code, changed.ActualRevision));

        var revoke = PairingFixture.Sign(peers.WindowsKey, scope.RecipientInstanceId, scope.ScopeDigest, DirectPeerProofKind.Revoke);
        Assert.False(AcceptedMetadataOutcome(await new DirectPeerAgreementJournal(store, NativeFixtureClock.Instance)
            .RecordAsync(scope.AgreementId, peers.WindowsIdentity, revoke, scope.AgreementRevision, token)).IsActive);
        var revoked = Assert.Single(AcceptedMetadataOutcome(await dispatcher.QueryAsync(query, request, token)));
        Assert.False(revoked.HasActiveConsent);
        Assert.Equal((held.Token, held.ThroughPosition), (revoked.Token, revoked.ThroughPosition));
        var denied = Assert.IsType<Outcome<DirectNativeMetadataResolutionReview>.Conflict>(await dispatcher.QueryAsync(choice, request, token));
        Assert.Equal("direct-peer-agreement-revoked", denied.Code);
        Assert.Equal(scope.AgreementRevision + 1, denied.ActualRevision);
    }
}
