using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Interrupts the first pull, mutates the source, and resumes the same committed catalog through both dispatchers.</summary>
    /// <remarks>2026-11-29: Bind TEST-PEERSYNC-001 to TLS, exact acknowledgment and platform-native desktop storage.</remarks>
    [Fact]
    public async Task StandaloneBaseline_ResumesPinnedCatalogAndConfirmsBothApplications()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(55));
        var token = deadline.Token;
        const string pinnedTitle = "Pinned title";
        var firstTrack = Guid.Parse("10278f14-e42c-4d20-bf39-85474bef5455");
        var anotherTrack = Guid.Parse("b5751f12-0873-4c19-9b9c-4adb8a3162b3");
        var playlistId = Guid.NewGuid();
        var ownLibrary = Guid.NewGuid();
        var selected = Guid.NewGuid();
        var receiverProfile = directory.CreateSubdirectory("baseline-target");
        var sourceSettings = await PrepareBaselineStoreAsync(directory, library,
            [BaselineTrack(firstTrack, pinnedTitle), BaselineTrack(anotherTrack, "Second track"), LargePlaylist(playlistId, firstTrack)], token);
        var targetSettings = await PrepareBaselineStoreAsync(receiverProfile, ownLibrary, [BaselineTrack(firstTrack, "Local title")], token);
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var targetVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault);
        await using var target = CreateDesktop(targetVault, receiverProfile, ownLibrary);
        var left = await OpenAsync(source, token);
        var right = await OpenAsync(target, token);
        var privateDraft = Success(await left.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.Empty()), Command(), token));
        Success(await left.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        Success(await right.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        var local = Assert.IsType<DirectPeerIdentity>((await ReadAsync(left, token)).LocalIdentity);
        var terms = new DirectPeerTerms(library, local.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None);
        var offer = await ProposeAsync(left, terms, token);
        var id = offer.Receipt.ProposalId;
        Success(await left.SendAsync(Decision(offer.Receipt), Command(), token));
        var reviewed = await WaitProposalAsync(right, id, proposal => proposal.RemotelyApproved, token);
        Success(await right.SendAsync(Decision(reviewed), Command(), token));
        var sourceAgreement = await WaitAgreementAsync(left, id, revoked: false, token);
        var targetAgreement = await WaitAgreementAsync(right, id, revoked: false, token);
        var targetStart = new StartDirectPeerSync(id, targetAgreement.Revision, selected, DirectPeerCatalogChoice.CreateSeparateCatalog, null);
        var targetOperation = Command();
        var admitted = Success(await right.SendAsync(targetStart, targetOperation, token));
        var waiting = Assert.Single((await ReadAsync(right, token)).Agreements);
        Assert.Null(Assert.Single((await ReadAsync(left, token)).Agreements).SnapshotId);
        Assert.Empty(Success(await right.QueryAsync(new GetDirectPeerCatalogPage(id), Request(), token)));

        Success(await right.SendAsync(new SetPeerDiscoveryEnabled(false, 1), Command(), token));
        await target.DisposeAsync();
        Success(await left.SendAsync(new StartDirectPeerSync(id, sourceAgreement.Revision, library, DirectPeerCatalogChoice.UseSourceCatalog, null), Command(), token));

        DirectPeerBaselineManifest captured;
        string originalTitle;
        using (var receiverStore = LiteDbDesktopPlaylistStore.Open(targetSettings.DatabasePath, allowCreate: false))
        {
            var clock = TimeProvider.System;
            var receiver = new DirectPeerBaselineJournal(receiverStore, ownLibrary);
            using var lease = Success(await new DirectPeerIdentityService(receiverStore.StoreId, receiverStore, targetVault, clock).OpenAsync(token));
            var authority = new DirectPeerAgreementJournal(receiverStore, clock);
            var pending = Assert.Single(Success(await receiver.PendingReceiversAsync(lease.Identity, token)));
            var index = new DirectPeerDiscoveryIndex(clock);
            await using var observer = DirectPeerLanDiscovery.Start($"Baseline probe {Guid.NewGuid():N}", 17842, index, clock, NullLogger.Instance);
            var route = await WaitForAsync(() => index.Read(true, 1).Candidates
                .Where(candidate => string.Equals(candidate.DisplayName, Environment.MachineName, StringComparison.Ordinal))
                .Select(candidate => index.Resolve(candidate.Id, candidate.Revision))
                .OfType<Outcome<DirectPeerAdvertisement>.Success>().Select(result => result.Value).FirstOrDefault(), token);

            (captured, originalTitle) = await VisitBaselineAsync(route, lease, authority, pending, async (channel, header, correlation) =>
            {
                var row = Assert.IsType<DirectPeerControlFrame>(await channel.ReadAsync(token));
                Assert.Equal(DirectPeerControlKind.BaselineRow, row.Kind);
                Assert.Equal(correlation, row.CorrelationId);
                Assert.Equal(row.Payload.Length - DirectPeerBaselineWire.ChunkHeader, DirectPeerBaselineWire.ValidateChunk(row.Payload, 0, 0, null));
                ImmutableArray<byte> bytes = [.. row.Payload.AsSpan()[DirectPeerBaselineWire.ChunkHeader..]];
                var record = Assert.IsType<CatalogSnapshotRecord>(DirectPeerBaselineProtocol.Decode(header, terms.RecordKinds, bytes));
                Success(await receiver.StageAsync(new(header, 0, [bytes]), lease.Identity, pending.Peer, token));
                return (header, Assert.IsType<ReplicaTrack>(record.Change.Entity).Title);
            }, token);

            var resume = Assert.Single(Success(await receiver.PendingReceiversAsync(lease.Identity, token)));
            Assert.Equal(1, resume.Pull.Offset);
            Assert.Equal(captured.SnapshotId, resume.Pull.SnapshotId);
            var wrongReceipt = resume with { Pull = resume.Pull with { Offset = captured.RowCount } };
            var rejected = await VisitBaselineAsync(route, lease, authority, wrongReceipt, async (channel, header, correlation) =>
            {
                Assert.Equal(captured, header);
                await channel.WriteAsync(new(DirectPeerControlKind.BaselineApplied, id, correlation, [.. new byte[32]]), token);
                return await channel.ReadAsync(token);
            }, token);
            Assert.Null(rejected);
            Assert.Equal(DirectPeerSyncStage.VerifiedBaseline, Assert.Single((await ReadAsync(left, token)).Agreements).SyncStage);
        }

        await source.DisposeAsync();
        using (var sourceStore = LiteDbDesktopPlaylistStore.Open(sourceSettings.DatabasePath, allowCreate: false))
            Success(await sourceStore.ApplyCatalogPageAsync(new(library, origin, 1, 2, 2,
                [new(2, origin, Guid.NewGuid(), [BaselineTrack(firstTrack, "Post-capture title")])]), token));

        await using var reopenedSource = CreateDesktop(sourceVault);
        await using var reopenedTarget = CreateDesktop(targetVault, receiverProfile, ownLibrary);
        var leftAgain = await OpenAsync(reopenedSource, token);
        var reopened = Assert.Single((await ReadAsync(leftAgain, token)).Agreements);
        var rightAgain = await OpenAsync(reopenedTarget, token);
        Assert.Equal(admitted, Success(await rightAgain.SendAsync(targetStart, new(Request(), targetOperation.OperationId), token)));
        Assert.Empty(Success(await rightAgain.QueryAsync(new GetDirectPeerCatalogPage(id), Request(), token)));
        Success(await rightAgain.SendAsync(new SetPeerDiscoveryEnabled(true, 2), Command(), token));
        var sourceReady = await WaitForAsync(async () => (await ReadAsync(leftAgain, token)).Agreements.FirstOrDefault(value => value.BaselinePeerConfirmed), token);
        var targetReady = await WaitForAsync(async () => (await ReadAsync(rightAgain, token)).Agreements.FirstOrDefault(value => value.BaselinePeerConfirmed), token);
        var received = Success(await rightAgain.QueryAsync(new GetDirectPeerCatalogPage(id), Request(), token));
        var pinned = Success(await leftAgain.QueryAsync(new GetDirectPeerCatalogPage(id), Request(), token));
        var sourceRows = Success(await leftAgain.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)), Request(), token));
        Assert.Equal("Post-capture title", sourceRows.Rows.Single(row => row.Id == firstTrack).Title);
        var ownRows = Success(await rightAgain.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)), Request(), token));
        var receivedTrack = Assert.IsType<ReplicaTrack>(received.Single(row => row.Change.RecordId == firstTrack).Change.Entity);
        var receivedPlaylist = Assert.IsType<ReplicaPlaylist>(received.Single(row => row.Change.RecordId == playlistId).Change.Entity);
        Assert.Equal(2000, receivedPlaylist.Entries.Select(entry => entry.EntryId).Distinct().Count());
        DirectPeerBaselineTransferAssertions.Verify(new(selected, library, waiting.SyncStage, waiting.SnapshotId, captured.SnapshotId,
            reopened.SnapshotId.GetValueOrDefault(), originalTitle, receivedTrack.Title, sourceReady.SnapshotId, targetReady.SnapshotId,
            sourceReady.LocalCatalogId, targetReady.LocalCatalogId, targetReady.VerifiedBaselineRows,
            sourceReady.Checkpoints.SingleOrDefault(checkpoint => checkpoint.OriginId == local.InstanceId)?.ReceivedThrough,
            targetReady.Checkpoints.SingleOrDefault(checkpoint => checkpoint.OriginId == local.InstanceId)?.ReceivedThrough,
            targetReady.BaselinePeerConfirmed, sourceReady.BaselinePeerConfirmed && pinned.Length == received.Length,
            receivedPlaylist.Entries.Length == 2000 && receivedPlaylist.Entries.All(entry => entry.TrackId == firstTrack),
            received.Any(row => row.Change.RecordId == privateDraft.DraftId), Assert.Single(ownRows.Rows).Title == "Local title"), 3, pinnedTitle);
    }

    private async Task<BootstrapSettings> PrepareBaselineStoreAsync(DirectoryInfo root, Guid catalog, ImmutableArray<CatalogFeedChange> rows, CancellationToken token)
    {
        var music = root.CreateSubdirectory("Music");
        var settings = JsonBootstrapFile.ResolveDefaults(root.FullName, music.FullName);
        var file = new JsonBootstrapFile(settings);
        Success(await file.WriteAsync(settings, (await file.ReadAsync(token)).Stamp, token));
        using var store = LiteDbDesktopPlaylistStore.Open(settings.DatabasePath, allowCreate: true);
        Success(await store.ApplyCatalogPageAsync(new(catalog, origin, 0, 1, 1, [new(1, origin, Guid.NewGuid(), rows)]), token));
        return settings;
    }

    private static async Task<T> VisitBaselineAsync<T>(DirectPeerAdvertisement route, DirectPeerIdentityLease lease, DirectPeerAgreementJournal authority,
        DirectPeerPendingBaseline pending, Func<DirectPeerControlChannel, DirectPeerBaselineManifest, Guid, Task<T>> receive, CancellationToken token)
    {
        using var socket = new TcpClient(AddressFamily.InterNetwork);
        await socket.ConnectAsync(IPAddress.Parse(route.Address), route.Port, token);
        await using var channel = await DirectPeerControlChannel.ConnectAsync(socket.GetStream(), lease.Certificate,
            pending.Peer.SubjectPublicKeyInfo, TimeProvider.System, token);
        await DirectPeerPairingSession.OpenAsync(channel, authority, lease.Identity, pending.Peer, token);
        var correlation = Guid.NewGuid();
        await channel.WriteAsync(new(DirectPeerControlKind.BaselinePull, pending.Pull.AgreementId, correlation, DirectPeerBaselineWire.Encode(pending.Pull)), token);
        var header = Assert.IsType<DirectPeerControlFrame>(await channel.ReadAsync(token));
        Assert.Equal(DirectPeerControlKind.BaselineManifest, header.Kind);
        Assert.Equal(correlation, header.CorrelationId);
        return await receive(channel, DirectPeerBaselineWire.ReadManifest(header.ScopeId, header.Payload), correlation);
    }

    private static CatalogFeedChange BaselineTrack(Guid id, string title) => new(CatalogEntityKind.Track, CatalogEntityOperation.Upsert, id,
        new ReplicaTrack(title, "test/clip.flac", null, null, null, null, null, null, null, null, null, false, null, false, null));

    private static CatalogFeedChange LargePlaylist(Guid playlist, Guid track) => new(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, playlist,
        new ReplicaPlaylist("Long committed playlist", 1, [.. Enumerable.Range(0, 2000).Select(_ => new PlaylistEntryData(Guid.NewGuid(), track))]));
}
