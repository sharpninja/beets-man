using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Commits while offline, loses a receipt after a durable prefix, and resumes both streams on standalone startup.</summary>
    /// <remarks>2026-11-29: Bind the same TEST-PEERSYNC-001 incremental assertions to the actual TLS listener and CQRS routes.</remarks>
    [Fact]
    public async Task StandaloneIncremental_ReconnectResumesBothAuthoredStreams()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(55));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var record = new DirectPeerRecordKey(CatalogEntityKind.Track, track);
        var localCatalog = Guid.NewGuid();
        var receivingCatalog = Guid.NewGuid();
        var receivingProfile = directory.CreateSubdirectory("incremental-receiver");
        var sourceSettings = await PrepareBaselineStoreAsync(directory, library, [BaselineTrack(track, "Shared track")], token);
        var receivingSettings = await PrepareBaselineStoreAsync(receivingProfile, localCatalog, [BaselineTrack(track, "Own track")], token);
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var targetVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault);
        await using var target = CreateDesktop(targetVault, receivingProfile, localCatalog);
        var left = await OpenAsync(source, token);
        var right = await OpenAsync(target, token);
        Success(await left.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        Success(await right.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        var sourceIdentity = Assert.IsType<DirectPeerIdentity>((await ReadAsync(left, token)).LocalIdentity);
        var recipientIdentity = Assert.IsType<DirectPeerIdentity>((await ReadAsync(right, token)).LocalIdentity);
        var terms = new DirectPeerTerms(library, sourceIdentity.InstanceId, DirectPeerRecordKinds.Catalog,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None);
        var offer = await ProposeAsync(left, terms, token);
        var id = offer.Receipt.ProposalId;
        Success(await left.SendAsync(Decision(offer.Receipt), Command(), token));
        var reviewed = await WaitProposalAsync(right, id, review => review.RemotelyApproved, token);
        Success(await right.SendAsync(Decision(reviewed), Command(), token));
        var sourceApproved = await WaitAgreementAsync(left, id, revoked: false, token);
        var targetApproved = await WaitAgreementAsync(right, id, revoked: false, token);
        Success(await left.SendAsync(new StartDirectPeerSync(id, sourceApproved.Revision, library, DirectPeerCatalogChoice.UseSourceCatalog, null), Command(), token));
        Success(await right.SendAsync(new StartDirectPeerSync(id, targetApproved.Revision, receivingCatalog, DirectPeerCatalogChoice.CreateSeparateCatalog, null), Command(), token));
        await WaitForAsync(async () => (await ReadAsync(left, token)).Agreements.FirstOrDefault(state => state.BaselinePeerConfirmed), token);
        var initial = await WaitForAsync(async () => (await ReadAsync(right, token)).Agreements.FirstOrDefault(state => state.BaselinePeerConfirmed), token);
        var snapshotId = initial.SnapshotId.GetValueOrDefault();
        Assert.NotEqual(Guid.Empty, snapshotId);
        Success(await right.SendAsync(new SetPeerDiscoveryEnabled(false, 1), Command(), token));
        await target.DisposeAsync();

        var revision = Success(await left.QueryAsync(new GetTrackRating(track), Request(), token)).TrackRevision;
        var first = Success(await left.SendAsync(new SetTrackRating(track, revision, 3), Command(), token));
        Success(await left.SendAsync(new SetTrackRating(track, first.TrackRevision, 4), Command(), token));

        long beforeReconnect;
        long upper;
        long firstSequence;
        long committedBeforeAck;
        using (var targetStore = LiteDbDesktopPlaylistStore.Open(receivingSettings.DatabasePath, allowCreate: false))
        {
            var clock = TimeProvider.System;
            var records = new DirectPeerRecordJournal(targetStore);
            using var local = Success(await new DirectPeerIdentityService(targetStore.StoreId, targetStore, targetVault, clock).OpenAsync(token));
            var pending = Assert.Single(Success(await records.PendingReceivesAsync(local.Identity, token)));
            beforeReconnect = pending.Pull.AfterSequence;
            var firstPage = pending.Pull with { Limit = 1 };
            using var socket = new TcpClient(AddressFamily.InterNetwork);
            var index = new DirectPeerDiscoveryIndex(clock);
            await using var browse = DirectPeerLanDiscovery.Start($"Incremental probe {Guid.NewGuid():N}", 17843, index, clock, NullLogger.Instance);
            var route = await WaitForAsync(() => index.Read(true, 1).Candidates
                .Where(candidate => string.Equals(candidate.DisplayName, Environment.MachineName, StringComparison.Ordinal))
                .Select(candidate => index.Resolve(candidate.Id, candidate.Revision)).OfType<Outcome<DirectPeerAdvertisement>.Success>()
                .Select(result => result.Value).FirstOrDefault(), token);
            await socket.ConnectAsync(IPAddress.Parse(route.Address), route.Port, token);
            await using var channel = await DirectPeerControlChannel.ConnectAsync(socket.GetStream(), local.Certificate, pending.Peer.SubjectPublicKeyInfo, clock, token);
            await DirectPeerPairingSession.OpenAsync(channel, new DirectPeerAgreementJournal(targetStore, clock), local.Identity, pending.Peer, token);
            var requestId = Guid.NewGuid();
            await channel.WriteAsync(new(DirectPeerControlKind.OperationsPull, id, requestId, DirectPeerRecordWire.Encode(firstPage)), token);
            var header = Assert.IsType<DirectPeerControlFrame>(await channel.ReadAsync(token));
            Assert.Equal(DirectPeerControlKind.OperationsPage, header.Kind);
            Assert.Equal(requestId, header.CorrelationId);
            var window = DirectPeerRecordWire.ReadPage(header.Payload, firstPage);
            upper = window.Upper;
            Assert.Equal(1, window.Count);
            var next = Assert.IsType<DirectPeerControlFrame>(await channel.ReadAsync(token));
            Assert.Equal(DirectPeerControlKind.OperationRow, next.Kind);
            Assert.Equal(requestId, next.CorrelationId);
            Assert.Equal(next.Payload.Length - DirectPeerBaselineWire.ChunkHeader, DirectPeerBaselineWire.ValidateChunk(next.Payload, 0, 0, null));
            var operation = DirectPeerRecordWire.ReadOperation(id, [.. next.Payload.AsSpan()[DirectPeerBaselineWire.ChunkHeader..]]);
            firstSequence = Success(await records.ReceiveAsync(operation, pending.Pull.ScopeDigest, local.Identity, pending.Peer, token)).Sequence;
            committedBeforeAck = Assert.Single(Success(await records.PendingReceivesAsync(local.Identity, token))).Pull.AfterSequence;
            // A wrong cumulative value cannot stand in for the receipt of the first page.
            await channel.WriteAsync(new(DirectPeerControlKind.OperationsAcknowledgment, id, requestId,
                DirectPeerRecordWire.EncodeAcknowledgment(snapshotId, upper)), token);
            Assert.Null(await channel.ReadAsync(token));
        }

        var beforeAck = Checkpoint(Assert.Single((await ReadAsync(left, token)).Agreements), sourceIdentity.InstanceId).PeerAcknowledgedThrough;
        await using var resumedTarget = CreateDesktop(targetVault, receivingProfile, localCatalog);
        var resumed = await OpenAsync(resumedTarget, token);
        Success(await resumed.SendAsync(new SetPeerDiscoveryEnabled(true, 2), Command(), token));
        var received = await WhenCheckpointAsync(resumed, id, sourceIdentity.InstanceId, cursor => cursor.ReceivedThrough == 2, token);
        var acknowledged = await WhenCheckpointAsync(left, id, sourceIdentity.InstanceId, cursor => cursor.PeerAcknowledgedThrough == 2, token);
        Success(await resumed.SendAsync(new SetPeerDiscoveryEnabled(false, 3), Command(), token));
        await resumedTarget.DisposeAsync();

        int? resumedRating;
        using (var targetStore = LiteDbDesktopPlaylistStore.Open(receivingSettings.DatabasePath, allowCreate: false))
        {
            var targetId = new DirectPeerPublicIdentity(recipientIdentity.InstanceId, targetVault.PublicKey);
            var latest = Success(await new DirectPeerRecordJournal(targetStore).ReadHeadsAsync(id, record, targetId, token));
            resumedRating = RatingFromHead(Assert.Single(latest.Versions));
            var change = BaselineTrack(track, "Shared track");
            change = change with { Entity = Assert.IsType<ReplicaTrack>(change.Entity) with { Rating = 5 } };
            Success(await ((IWriteUnitOfWork<IDirectPeerRecordRepository>)targetStore).ExecuteAsync(repository =>
                DirectPeerRecordJournal.AppendInTransaction(repository, id, targetId, Guid.NewGuid(), change), token));
        }

        await using var reverseTarget = CreateDesktop(targetVault, receivingProfile, localCatalog);
        var reverse = await OpenAsync(reverseTarget, token);
        Success(await reverse.SendAsync(new SetPeerDiscoveryEnabled(true, 4), Command(), token));
        var reverseReceived = await WhenCheckpointAsync(left, id, recipientIdentity.InstanceId, cursor => cursor.ReceivedThrough == 1, token);
        var reverseAcknowledged = await WhenCheckpointAsync(reverse, id, recipientIdentity.InstanceId, cursor => cursor.PeerAcknowledgedThrough == 1, token);
        await source.DisposeAsync();
        await reverseTarget.DisposeAsync();

        using var leftStore = LiteDbDesktopPlaylistStore.Open(sourceSettings.DatabasePath, allowCreate: false);
        using var rightStore = LiteDbDesktopPlaylistStore.Open(receivingSettings.DatabasePath, allowCreate: false);
        var sourceActor = new DirectPeerPublicIdentity(sourceIdentity.InstanceId, sourceVault.PublicKey);
        var targetActor = new DirectPeerPublicIdentity(recipientIdentity.InstanceId, targetVault.PublicKey);
        var verifiedLeft = new DirectPeerRecordJournal(leftStore);
        var verifiedRight = new DirectPeerRecordJournal(rightStore);
        var leftHead = Success(await verifiedLeft.ReadHeadsAsync(id, record, sourceActor, token));
        var authored = Success(await verifiedLeft.ReadOutboxAsync(id, offer.Receipt.TermsDigest, sourceActor, targetActor, 0, null, 10, token));
        var reverseAuthored = Success(await verifiedRight.ReadOutboxAsync(id, offer.Receipt.TermsDigest, targetActor, sourceActor, 0, null, 10, token));
        DirectPeerIncrementalAssertions.Verify(new(beforeReconnect, upper, firstSequence, committedBeforeAck, beforeAck, received.ReceivedThrough,
            acknowledged.PeerAcknowledgedThrough, resumedRating, reverseReceived.ReceivedThrough, reverseAcknowledged.PeerAcknowledgedThrough,
            RatingFromHead(Assert.Single(leftHead.Versions)), authored.Operations.Length, reverseAuthored.Operations.Length));
    }

    private Task<DirectPeerCheckpoint> WhenCheckpointAsync(IRequestDispatcher workspace, Guid id, Guid actor,
        Func<DirectPeerCheckpoint, bool> matches, CancellationToken token) => WaitForAsync(async () => (await ReadAsync(workspace, token)).Agreements
            .Where(state => state.AgreementId == id).SelectMany(state => state.Checkpoints).FirstOrDefault(cursor => cursor.OriginId == actor && matches(cursor)), token);

    private static DirectPeerCheckpoint Checkpoint(DirectPeerAgreementProjection state, Guid origin) => state.Checkpoints.Single(cursor => cursor.OriginId == origin);

    private static int? RatingFromHead(DirectPeerVersion version) => Assert.IsType<ReplicaTrack>(
        Assert.IsType<CatalogFeedChange>(JsonSerializer.Deserialize<CatalogFeedChange>(version.Value.CanonicalValue.AsSpan())).Entity).Rating;
}
