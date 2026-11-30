using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.DirectPeerBaselineAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerAgreementPersistenceTests
{
    /// <summary>Binds the mock-proven observations to real writes and two desktop database restarts.</summary>
    /// <remarks>2026-11-29: Bind TEST-PEERSYNC-001 restart, payload replay, stable IDs, and dual checkpoint publication.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BaselineStagesReopensAndPublishesBothCursors(bool separate)
    {
        using var peers = new PeerFixture(Library);
        var id = peers.Transcript.ProposalId;
        var path = Path.Combine(directory.FullName, "baseline.db");
        var (manifest, firstRow, secondRow) = BaselinePayload(peers);
        var command = SyncSelection(id, separate);
        var operation = Guid.NewGuid();
        State partial;
        State reopened;
        State afterInvalid;
        State verified;
        DirectPeerSyncAdmission admitted;
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
        {
            await ApproveBaselineAsync(store, peers);
            if (separate)
                await SeedOwnCatalogAsync(store, peers.Responder.InstanceId);
            var receiver = new DirectPeerBaselineJournal(store, ExistingCatalog);
            admitted = BaselineSuccess(await receiver.AdmitAsync(peers.Responder, command, operation, token));
            Assert.Equal(DirectPeerSyncStage.Admitted, admitted.Stage);
            BaselineSuccess(await receiver.StageAsync(new(manifest, 0, [firstRow]), peers.Responder, peers.Initiator, token));
            partial = await ObserveBaselineAsync(store, receiver, peers);
        }

        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
        {
            var receiver = new DirectPeerBaselineJournal(store, ExistingCatalog);
            reopened = await ObserveBaselineAsync(store, receiver, peers);
            var changed = await receiver.StageAsync(new(manifest with { SourceThroughSequence = HighWater + 1 }, 1, [secondRow]),
                peers.Responder, peers.Initiator, token);
            Assert.Equal("direct-peer-baseline-snapshot-mismatch", FailureCode(changed));
            var notReady = await receiver.ActivateAsync(manifest, peers.Responder, peers.Initiator, token);
            Assert.Equal("direct-peer-baseline-incomplete", FailureCode(notReady));
            afterInvalid = await ObserveBaselineAsync(store, receiver, peers);
            BaselineSuccess(await receiver.StageAsync(new(manifest, 0, [firstRow, secondRow]), peers.Responder, peers.Initiator, token));
            verified = await ObserveBaselineAsync(store, receiver, peers);
        }

        using var restored = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        var ready = new DirectPeerBaselineJournal(restored, ExistingCatalog);
        var beforeActivation = await ObserveBaselineAsync(restored, ready, peers);
        BaselineSuccess(await ready.ActivateAsync(manifest, peers.Responder, peers.Initiator, token));
        var activated = await ObserveBaselineAsync(restored, ready, peers);
        BaselineSuccess(await ready.ActivateAsync(manifest, peers.Responder, peers.Initiator, token));
        BaselineSuccess(await ready.StageAsync(new(manifest, 0, [firstRow, secondRow]), peers.Responder, peers.Initiator, token));
        var replay = BaselineSuccess(await ready.AdmitAsync(peers.Responder, command, operation, token));
        Assert.Equal(admitted, replay);
        Verify(new(partial, reopened, afterInvalid, verified, beforeActivation, activated, await ObserveBaselineAsync(restored, ready, peers),
            admitted.JobId, replay.JobId), separate);
    }

    /// <summary>Rejects unsafe publication and rolls back the entire final page when any of its bytes fail verification.</summary>
    /// <remarks>2026-11-29: Exercise blocked authority and rejected payloads for TEST-PEERSYNC-001 on the real write lane.</remarks>
    [Fact]
    public async Task BaselineRejectsMismatchedScopeAndPayload()
    {
        using var peers = new PeerFixture(Library);
        var ids = peers.Transcript.ProposalId;
        var command = SyncSelection(ids, separate: true);
        var operation = Guid.NewGuid();
        var (manifest, firstRow, secondRow) = BaselinePayload(peers);
        using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(directory.FullName, "unsafe.db"), allowCreate: true);
        var agreements = new DirectPeerAgreementJournal(store, peers.Clock);
        var receiver = new DirectPeerBaselineJournal(store, ExistingCatalog);
        BaselineSuccess(await agreements.OpenAsync(peers.Transcript, peers.Responder, peers.Initiator, token));
        BaselineSuccess(await agreements.RecordAsync(ids, peers.Initiator, peers.SignInitiator(DirectPeerProofKind.Approve), 1, token));
        var pending = await receiver.AdmitAsync(peers.Responder, command, operation, token);
        BaselineSuccess(await agreements.RecordAsync(ids, peers.Responder, peers.SignResponder(DirectPeerProofKind.Approve), 2, token));
        await SeedOwnCatalogAsync(store, peers.Responder.InstanceId);
        var nonempty = await receiver.AdmitAsync(peers.Responder, SyncSelection(ids, separate: false), Guid.NewGuid(), token);

        BaselineSuccess(await receiver.AdmitAsync(peers.Responder, command, operation, token));
        var changedRequest = await receiver.AdmitAsync(peers.Responder, command with { ExpectedAgreementRevision = 2 }, operation, token);
        var gap = await receiver.StageAsync(new(manifest, 1, [secondRow]), peers.Responder, peers.Initiator, token);
        var wrong = await receiver.StageAsync(new(manifest, 0, [firstRow]), peers.Responder,
            peers.Initiator with { SubjectPublicKeyInfo = peers.Responder.SubjectPublicKeyInfo }, token);
        BaselineSuccess(await receiver.StageAsync(new(manifest, 0, [firstRow]), peers.Responder, peers.Initiator, token));
        var mismatchedManifest = await receiver.StageAsync(new(manifest with { SnapshotId = Guid.NewGuid() }, 1, [secondRow]),
            peers.Responder, peers.Initiator, token);
        var mismatchedRow = await receiver.StageAsync(new(manifest, 0, [secondRow]), peers.Responder, peers.Initiator, token);
        var corrupt = await receiver.StageAsync(new(manifest, 1, [Payload(TrackTwo, "Different payload")]), peers.Responder, peers.Initiator, token);
        var partial = await ObserveBaselineAsync(store, receiver, peers);
        Assert.Equal(1, partial.VerifiedRows);
        Assert.Empty(partial.VisibleTracks);
        BaselineSuccess(await receiver.StageAsync(new(manifest, 1, [secondRow]), peers.Responder, peers.Initiator, token));
        var writes = (IWriteUnitOfWork<IDirectPeerBaselineRepository>)store;
        var rolledBack = await writes.ExecuteAsync<bool>(repository =>
        {
            var job = Assert.IsType<DirectPeerBaselineProgress>(repository.ReadBaseline(ids)).Job;
            repository.ActivateBaseline(job, manifest);
            Assert.Equal(2, Assert.IsType<DirectPeerBaselineProgress>(repository.ReadBaseline(ids)).Checkpoints.Length);
            return new Outcome<bool>.Conflict("fixture-publication-rollback", null);
        }, token);
        Assert.Equal("fixture-publication-rollback", FailureCode(rolledBack));
        var afterRollback = await ObserveBaselineAsync(store, receiver, peers);
        Assert.Equal(DirectPeerSyncStage.VerifiedBaseline, afterRollback.Stage);
        Assert.Null(afterRollback.BoundCatalog);
        Assert.Null(afterRollback.SourceCheckpoint);
        Assert.Null(afterRollback.LocalCheckpoint);
        Assert.Empty(afterRollback.VisibleTracks);
        BaselineSuccess(await agreements.RecordAsync(ids, peers.Responder, peers.SignResponder(DirectPeerProofKind.Revoke), 3, token));
        var revoked = await receiver.ActivateAsync(manifest, peers.Responder, peers.Initiator, token);
        var afterRevocation = await ObserveBaselineAsync(store, receiver, peers);
        Assert.Equal(DirectPeerSyncStage.Revoked, afterRevocation.Stage);
        Assert.Null(afterRevocation.BoundCatalog);
        Assert.Null(afterRevocation.SourceCheckpoint);
        Assert.Empty(afterRevocation.VisibleTracks);
        Verify(new Rejections(FailureCode(pending), FailureCode(nonempty), FailureCode(changedRequest), FailureCode(gap), FailureCode(wrong),
            FailureCode(mismatchedManifest), FailureCode(mismatchedRow), FailureCode(corrupt), FailureCode(revoked)));
    }

    private async Task ApproveBaselineAsync(LiteDbDesktopPlaylistStore store, PeerFixture peers)
    {
        var agreements = new DirectPeerAgreementJournal(store, peers.Clock);
        BaselineSuccess(await agreements.OpenAsync(peers.Transcript, peers.Responder, peers.Initiator, token));
        BaselineSuccess(await agreements.RecordAsync(peers.Transcript.ProposalId, peers.Initiator, peers.SignInitiator(DirectPeerProofKind.Approve), 1, token));
        BaselineSuccess(await agreements.RecordAsync(peers.Transcript.ProposalId, peers.Responder, peers.SignResponder(DirectPeerProofKind.Approve), 2, token));
    }

    private async Task SeedOwnCatalogAsync(LiteDbDesktopPlaylistStore store, Guid origin)
    {
        Assert.Equal(1, BaselineSuccess(await store.AddIndexedMusicAsync(new(ExistingCatalog, origin),
            [TrackChange(TrackOne, "Existing library metadata")], token)));
    }

    private async Task<State> ObserveBaselineAsync(LiteDbDesktopPlaylistStore store, DirectPeerBaselineJournal receiver, PeerFixture peers)
    {
        var id = peers.Transcript.ProposalId;
        var progress = Assert.IsType<DirectPeerBaselineProgress>(BaselineSuccess(await receiver.ReadAsync(id, peers.Responder, token)));
        var result = BaselineSuccess(await receiver.ReadPublishedRowsAsync(id, peers.Responder, 0, 10, token));
        var own = new LiteDbCatalogReader(store, ExistingCatalog, directory.FullName, () => false);
        var other = BaselineSuccess(await own.HandleAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)),
            new RequestContext(Guid.NewGuid(), peers.Responder.InstanceId), token));
        if (!result.IsEmpty && !other.Rows.IsEmpty)
            Assert.Equal("Existing library metadata", Assert.Single(other.Rows).Title);
        return new(progress.BoundCatalogId, progress.Manifest?.SnapshotId, progress.VerifiedRows, progress.Stage,
            progress.Checkpoints.SingleOrDefault(cursor => cursor.OriginId == peers.Initiator.InstanceId)?.ReceivedThrough,
            progress.Checkpoints.SingleOrDefault(cursor => cursor.OriginId == peers.Responder.InstanceId)?.ReceivedThrough,
            result.Select(row => row.Change.RecordId).ToArray(), other.Rows.Select(row => row.Id).ToArray());
    }

    private static StartDirectPeerSync SyncSelection(Guid id, bool separate) => new(id, 3, separate ? SeparateCatalog : ExistingCatalog,
        separate ? DirectPeerCatalogChoice.CreateSeparateCatalog : DirectPeerCatalogChoice.UseEmptyCatalog, null);

    private static (DirectPeerBaselineManifest Manifest, ImmutableArray<byte> First, ImmutableArray<byte> Second) BaselinePayload(PeerFixture peers)
    {
        var first = Payload(TrackOne, "First baseline track");
        var second = Payload(TrackTwo, "Second baseline track");
        var manifest = new DirectPeerBaselineManifest(peers.Transcript.ProposalId, Library, Snapshot, peers.Initiator.InstanceId,
            peers.Responder.InstanceId, HighWater, 2, string.Empty);
        using MemoryStream bytes = new();
        bytes.Write("BeetsMan.DirectPeer.Baseline.v1"u8);
        foreach (var id in new[] { manifest.AgreementId, manifest.LibraryId, manifest.SnapshotId, manifest.SourceId, manifest.TargetId })
            bytes.Write(id.ToByteArray(bigEndian: true));
        Span<byte> fields = stackalloc byte[20];
        BinaryPrimitives.WriteInt64BigEndian(fields, HighWater);
        BinaryPrimitives.WriteInt32BigEndian(fields[8..], 2);
        BinaryPrimitives.WriteInt32BigEndian(fields[12..], first.Length);
        BinaryPrimitives.WriteInt32BigEndian(fields[16..], second.Length);
        bytes.Write(fields[..16]);
        bytes.Write(first.AsSpan());
        bytes.Write(fields[16..]);
        bytes.Write(second.AsSpan());
        return (manifest with { Digest = Convert.ToHexString(SHA256.HashData(bytes.ToArray())) }, first, second);
    }

    private static ImmutableArray<byte> Payload(Guid track, string title) => [.. JsonSerializer.SerializeToUtf8Bytes(new CatalogSnapshotRecord(1, TrackChange(track, title)))];

    private static CatalogFeedChange TrackChange(Guid track, string title) => new(CatalogEntityKind.Track, CatalogEntityOperation.Upsert, track,
        new ReplicaTrack(title, "artist/track.flac", null, null, null, null, null, null, null, null, null, false, null, false, null));

    private static T BaselineSuccess<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;

    private static string FailureCode<T>(Outcome<T> outcome) => outcome switch
    {
        Outcome<T>.Invalid invalid => Assert.Single(invalid.Issues).Code,
        Outcome<T>.Conflict conflict => conflict.Code,
        _ => throw new InvalidOperationException($"Expected a typed validation or conflict failure, received {outcome}.")
    };
}
