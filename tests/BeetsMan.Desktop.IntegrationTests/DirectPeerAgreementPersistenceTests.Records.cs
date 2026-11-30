using System.Collections.Immutable;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Xunit;
using static BeetsMan.Testing.DirectPeerBaselineAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerAgreementPersistenceTests
{
    /// <summary>Commits a real rating batch, interrupts an incoming transaction, and converges two competing histories.</summary>
    /// <remarks>2026-11-29: Bind shared TEST-PEERSYNC-001 assertions to FR-PEERSYNC-001#ac-committed-records.</remarks>
    [Fact]
    public async Task CommittedRatingPreservesLineageAndAcknowledgments()
    {
        using var peers = new PeerFixture(Library);
        var sourcePath = Path.Combine(directory.FullName, "record-source.db");
        var targetPath = Path.Combine(directory.FullName, "record-target.db");
        var source = peers.Initiator;
        var target = peers.Responder;
        var agreement = peers.Transcript.ProposalId;
        var track = Guid.NewGuid();
        var record = new DirectPeerRecordKey(CatalogEntityKind.Track, track);
        var request = new RequestContext(Guid.NewGuid(), Guid.NewGuid());
        var origin = new LibraryBatchScope(Library, request.OriginInstanceId!.Value);
        var root = Guid.NewGuid();
        DirectPeerBaselineManifest manifest;
        DirectPeerRecordOperation authored;
        DirectPeerRecordOperation alternative;
        long before;
        long after;

        using (var left = LiteDbDesktopPlaylistStore.Open(sourcePath, allowCreate: true))
        using (var right = LiteDbDesktopPlaylistStore.Open(targetPath, allowCreate: true))
        {
            manifest = await PrepareRecordScopeAsync(left, right, peers, track, origin.OriginInstanceId);
            var sourceBatch = new LibraryBatchHandlers(origin, left, new StandaloneLibraryBatchPublisher(left));
            var builder = sourceBatch.Register(new RequestDispatcher.Builder());
            new TrackRatingHandlers(origin, left, left, sourceBatch).Register(builder);
            var routes = builder.Build();
            BaselineSuccess(await routes.SendAsync(new SetLibraryBatchMode(true, 0), new(request, Guid.NewGuid()), token));
            var draft = BaselineSuccess(await routes.SendAsync(new SetTrackRating(track, 1, 1), new(request, Guid.NewGuid()), token));
            Assert.NotNull(draft.Stage);
            var abandoned = BaselineSuccess(await routes.QueryAsync(new GetLibraryBatchReview(), request, token));
            BaselineSuccess(await routes.SendAsync(new RevertLibraryBatch(abandoned.Version), new(request, Guid.NewGuid()), token));
            var staged = BaselineSuccess(await routes.SendAsync(new SetTrackRating(track, 1, 3), new(request, Guid.NewGuid()), token));
            Assert.NotNull(staged.Stage);
            before = BaselineSuccess(await new DirectPeerRecordJournal(left).ReadOutboxAsync(agreement, peers.Digest, source, target, 0, null, 10, token)).UpperSequence;
            var review = BaselineSuccess(await routes.QueryAsync(new GetLibraryBatchReview(), request, token));
            var commit = new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value));
            var firstCommit = BaselineSuccess(await routes.SendAsync(commit, new(request, root), token));
            Assert.Equal(firstCommit, BaselineSuccess(await routes.SendAsync(commit, new(request, root), token)));
            var published = BaselineSuccess(await new DirectPeerRecordJournal(left).ReadOutboxAsync(agreement, peers.Digest, source, target, 0, null, 10, token));
            after = published.UpperSequence;
            authored = Assert.Single(published.Operations);
            alternative = BaselineSuccess(await ((IWriteUnitOfWork<IDirectPeerRecordRepository>)right).ExecuteAsync(repository =>
                DirectPeerRecordJournal.AppendInTransaction(repository, agreement, target, Guid.NewGuid(), RatingMutation(track, 4)), token));
        }

        using var sourceReopened = LiteDbDesktopPlaylistStore.Open(sourcePath, allowCreate: false);
        using var targetReopened = LiteDbDesktopPlaylistStore.Open(targetPath, allowCreate: false);
        var sender = new DirectPeerRecordJournal(sourceReopened);
        var receiver = new DirectPeerRecordJournal(targetReopened);
        var rightWrites = (IWriteUnitOfWork<IDirectPeerRecordRepository>)targetReopened;
        var leftWrites = (IWriteUnitOfWork<IDirectPeerRecordRepository>)sourceReopened;
        var beforeReceive = await ReadReceivedAsync(targetReopened, agreement, target, source.InstanceId);
        var gap = await receiver.ReceiveAsync(DirectPeerRecordProtocol.Create(manifest, source.InstanceId, Guid.NewGuid(), 2,
            RatingMutation(track, 2), [authored.Version]), peers.Digest, target, source, token);
        var missing = await receiver.ReceiveAsync(DirectPeerRecordProtocol.Create(manifest, source.InstanceId, Guid.NewGuid(), 1,
            RatingMutation(track, 2), [new(source.InstanceId, Guid.NewGuid())]), peers.Digest, target, source, token);
        var forced = await rightWrites.ExecuteAsync<bool>(repository =>
        {
            BaselineSuccess(DirectPeerRecordJournal.ApplyInTransaction(repository, authored, peers.Digest, target, source));
            Assert.NotNull(repository.FindReceipt(agreement, authored.Version));
            Assert.Equal(1, repository.ReadBaseline(agreement)!.Checkpoints.Single(checkpoint => checkpoint.OriginId == source.InstanceId).ReceivedThrough);
            return new Outcome<bool>.Conflict("fixture-rollback", null);
        }, token);
        Assert.Equal("fixture-rollback", FailureCode(forced));
        var afterRollback = await ReadReceivedAsync(targetReopened, agreement, target, source.InstanceId);
        var rollbackLeftReceipt = BaselineSuccess(await rightWrites.ExecuteAsync<bool>(repository =>
            new Outcome<bool>.Success(repository.FindReceipt(agreement, authored.Version) is not null || repository.FindOperation(agreement, authored.Version) is not null), token));
        var receipt = BaselineSuccess(await receiver.ReceiveAsync(authored, peers.Digest, target, source, token));
        var afterReceive = await ReadReceivedAsync(targetReopened, agreement, target, source.InstanceId);
        var exact = BaselineSuccess(await receiver.ReceiveAsync(authored, peers.Digest, target, source, token));
        var afterReplay = await ReadReceivedAsync(targetReopened, agreement, target, source.InstanceId);
        var changed = DirectPeerRecordProtocol.Create(manifest, source.InstanceId, root, 1, RatingMutation(track, 2), authored.Parents);
        var changedReplay = await receiver.ReceiveAsync(changed, peers.Digest, target, source, token);
        var outbound = BaselineSuccess(await receiver.ReadOutboxAsync(agreement, peers.Digest, target, source, 0, null, 10, token));
        Assert.Equal(alternative.Version, Assert.Single(outbound.Operations).Version);
        var otherReceipt = BaselineSuccess(await sender.ReceiveAsync(alternative, peers.Digest, source, target, token));
        var leftHeads = BaselineSuccess(await sender.ReadHeadsAsync(agreement, record, source, token));
        var rightHeads = BaselineSuccess(await receiver.ReadHeadsAsync(agreement, record, target, token));
        Assert.Equal(receipt.ConflictId, otherReceipt.ConflictId);
        Assert.Equal(receipt.ConflictId, rightHeads.ConflictId);
        Assert.Equal("direct-peer-acknowledgment-out-of-range", FailureCode(await sender.AcknowledgeAsync(agreement, peers.Digest, source, target, 2, token)));
        Assert.Equal(1, BaselineSuccess(await sender.AcknowledgeAsync(agreement, peers.Digest, source, target, receipt.Sequence, token)));
        Assert.Equal(1, BaselineSuccess(await sender.AcknowledgeAsync(agreement, peers.Digest, source, target, 0, token)));

        var competing = leftHeads.Versions.Select(Rating).Order().ToArray();
        Assert.Equal(competing, rightHeads.Versions.Select(Rating).Order().ToArray());
        var staleResolution = await leftWrites.ExecuteAsync(repository =>
            DirectPeerRecordJournal.AppendInTransaction(repository, agreement, source, Guid.NewGuid(), RatingMutation(track, 5), [authored.Version]), token);
        Assert.Equal("direct-peer-record-review-required", FailureCode(staleResolution));
        var resolution = BaselineSuccess(await leftWrites.ExecuteAsync(repository => DirectPeerRecordJournal.AppendInTransaction(repository,
            agreement, source, Guid.NewGuid(), RatingMutation(track, 5), [.. leftHeads.Versions.Select(head => head.Id)]), token));
        Assert.Equal(2, resolution.Sequence);
        Assert.Null(BaselineSuccess(await receiver.ReceiveAsync(resolution, peers.Digest, target, source, token)).ConflictId);
        var leftResolved = BaselineSuccess(await sender.ReadHeadsAsync(agreement, record, source, token));
        var rightResolved = BaselineSuccess(await receiver.ReadHeadsAsync(agreement, record, target, token));
        Assert.Null(leftResolved.ConflictId);
        Assert.Null(rightResolved.ConflictId);
        var storedAgreement = new DirectPeerAgreementJournal(targetReopened, peers.Clock);
        BaselineSuccess(await storedAgreement.RecordAsync(agreement, target, peers.SignResponder(DirectPeerProofKind.Revoke), 3, token));
        var revoked = await receiver.ReceiveAsync(resolution, peers.Digest, target, source, token);

        DirectPeerCommitAssertions.Verify(new(before, after, root, authored.RootOperationId, authored.Parents.Length, beforeReceive,
            afterRollback, rollbackLeftReceipt, afterReceive, afterReplay, exact == receipt, FailureCode(changedReplay), FailureCode(gap),
            FailureCode(missing), outbound.Operations.Any(operation => operation.Version == authored.Version), leftHeads.ConflictId!, rightHeads.ConflictId!,
            competing, Rating(Assert.Single(leftResolved.Versions)), Rating(Assert.Single(rightResolved.Versions)), rightResolved.Versions.Length, FailureCode(revoked)));
    }

    private async Task<DirectPeerBaselineManifest> PrepareRecordScopeAsync(LiteDbDesktopPlaylistStore left, LiteDbDesktopPlaylistStore right,
        PeerFixture peers, Guid track, Guid origin)
    {
        var id = peers.Transcript.ProposalId;
        var source = peers.Initiator;
        var target = peers.Responder;
        Assert.Equal(1, BaselineSuccess(await left.AddIndexedMusicAsync(new(Library, origin), [RatingMutation(track, 2)], token)));
        BaselineSuccess(await ((IWriteUnitOfWork<IDirectPeerIdentityRepository>)left).ExecuteAsync<bool>(repository =>
        {
            repository.Add(new(source, "fixture-key", 1));
            return new Outcome<bool>.Success(true);
        }, token));
        await ApproveBaselineAsync(left, peers);
        await ApproveBaselineAsync(right, peers);
        var sourceJournal = new DirectPeerBaselineJournal(left, Library);
        var targetJournal = new DirectPeerBaselineJournal(right, ExistingCatalog);
        BaselineSuccess(await sourceJournal.AdmitAsync(source, new(id, 3, Library, DirectPeerCatalogChoice.UseSourceCatalog, null), Guid.NewGuid(), token));
        BaselineSuccess(await targetJournal.AdmitAsync(target, new(id, 3, SeparateCatalog, DirectPeerCatalogChoice.CreateSeparateCatalog, null), Guid.NewGuid(), token));
        var pull = new DirectPeerBaselinePull(id, peers.Digest, null, 0);
        var manifest = BaselineSuccess(await sourceJournal.CaptureSourceAsync(pull, source, target, token));
        Assert.Equal(1, manifest.RowCount);
        var row = BaselineSuccess(await sourceJournal.ReadSourceRowAsync(pull, manifest, 0, source, target, token));
        BaselineSuccess(await targetJournal.StageAsync(new(manifest, 0, [row]), target, source, token));
        BaselineSuccess(await targetJournal.ActivateAsync(manifest, target, source, token));
        BaselineSuccess(await sourceJournal.ConfirmSourceAsync(pull, manifest, manifest.Digest, source, target, token));
        BaselineSuccess(await targetJournal.ConfirmReceiverAsync(manifest, target, source, token));
        return manifest;
    }

    private async Task<long> ReadReceivedAsync(LiteDbDesktopPlaylistStore store, Guid agreement, DirectPeerPublicIdentity local, Guid origin)
    {
        var state = Assert.IsType<DirectPeerBaselineProgress>(BaselineSuccess(await new DirectPeerBaselineJournal(store, ExistingCatalog).ReadAsync(agreement, local, token)));
        return state.Checkpoints.Single(checkpoint => checkpoint.OriginId == origin).ReceivedThrough;
    }

    private static CatalogFeedChange RatingMutation(Guid track, int stars) => new(CatalogEntityKind.Track, CatalogEntityOperation.Upsert, track,
        new ReplicaTrack("Direct rating", "artist/direct.flac", null, null, null, null, null, null, null, stars, null, false, null, false, null));

    private static int? Rating(DirectPeerVersion version) => Assert.IsType<ReplicaTrack>(
        Assert.IsType<CatalogFeedChange>(JsonSerializer.Deserialize<CatalogFeedChange>(version.Value.CanonicalValue.AsSpan())).Entity).Rating;
}
