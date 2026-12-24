using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.Slice003RetainedMapperAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Binds exact staged reviews, independently accepted local native edits and agreement delivery to the production app store.</summary>
/// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind and TR-RECORDS-ARCH-001#ac-litedb-c4-entities retain the durable local/peer owning boundary.</remarks>
public sealed class NativeEditOutboxBindingTests
{
    private static readonly Guid Library = Guid.Parse("077dffcf-6e3a-455d-b6e2-90db5298b674");
    private static readonly Guid Catalog = Guid.Parse("94d0544a-5a0a-43b6-8755-6e0469e549ba");
    private static readonly Guid Origin = Guid.Parse("e4a05375-819e-4d3c-bb57-b443b1084d18");
    private static readonly Guid DirectAgreement = Guid.Parse("e6a8e6f0-d102-48b8-945f-99f2b9c382da");
    private static readonly Guid RegisteredAgreement = Guid.Parse("fb2a7ad0-3ec7-4625-9aaa-a388efd76bff");
    private static readonly Guid DirectRecipient = Guid.Parse("2a42ed37-02de-4f9e-ba21-a59ca0c37674");
    private static readonly Guid RegisteredRecipient = Guid.Parse("09fb4d03-4a9b-4e01-847f-9b4d15ccce17");
    private static readonly Guid InactiveAgreement = Guid.NewGuid();

    /// <summary>Reopens a partial offline batch with exact local receipts and exposes delivery only after complete finalization.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit and FR-LIBRARYREPLICA-001#ac-durable-reconciliation verify approval, physical replay, revoked scope, and original acknowledgment.</remarks>
    [Fact]
    public async Task NativeMetadataBatchCommitsLocallyAndOnlyFinalizedReviewBecomesDeliverable()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-edit-outbox-");
        var path = Path.Combine(root.FullName, "desktop.db");
        var scope = new LibraryBatchScope(Library, Origin);
        var request = new RequestContext(Guid.NewGuid(), Origin);
        var first = Edit(19, 18, "First approved title");
        var second = Edit(82, 22, "Second approved title");
        var approvalOperation = Guid.NewGuid();
        var worker = new OwningWorker(second.Key.OperationId);
        try
        {
            await SeedNativeOutboxBinding(path, root.FullName, first, second, token);
            LibraryBatchReview review;
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var outbox = (INativeEditOutbox)store;
                var handler = new LibraryBatchHandlers(scope, store, new NativeLocalBatchPublisher(outbox, worker, new FailIfLegacyCalled()));
                Accepted(await handler.HandleAsync(new SetLibraryBatchMode(true, 0), new(request, Guid.NewGuid()), token));
                Accepted(await handler.StageAsync(new LibraryBatchChange.NativeMetadata(first), new(request, first.Key.OperationId), token));
                Accepted(await handler.StageAsync(new LibraryBatchChange.NativeMetadata(second), new(request, second.Key.OperationId), token));
                review = Accepted(await handler.HandleAsync(new GetLibraryBatchReview(), request, token));
                Assert.IsType<Outcome<ImmutableArray<NativeEditOutboxEntry>>.Conflict>(
                    await outbox.PrepareNativeEditBatchAsync(scope, review, approvalOperation, token));
                Assert.Equal(0L, Accepted(await outbox.ReadNativeEditDeliveryPositionAsync(Library, DirectAgreement, Origin, token)));
                Assert.Empty(worker.Applies);

                var commit = new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value));
                Assert.IsType<Outcome<LibraryBatchCommitReceipt>.DependencyFailure>(await handler.HandleAsync(commit, new(request, approvalOperation), token));
                Assert.Equal(0L, Accepted(await outbox.ReadNativeEditDeliveryPositionAsync(Library, DirectAgreement, Origin, token)));
                Assert.Null(Accepted(await outbox.ReadNativeEditDeliveryAsync(Library, DirectAgreement, Origin, DirectRecipient, 1, token)));
            }
            using (var db = new LiteDatabase(path))
            {
                var rows = db.GetCollection<BsonDocument>("native_edit_outbox");
                Assert.Equal("Accepted", FindOutboxRow(rows, first)["DeliveryState"].AsDocument["State"].AsString);
                Assert.Equal("Prepared", FindOutboxRow(rows, second)["DeliveryState"].AsDocument["State"].AsString);
                Assert.DoesNotContain(db.GetCollection<BsonDocument>("library_batch_receipts").FindAll(), row => row["Kind"].AsString == "Commit");
            }

            NativeEditDelivery delivered;
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var outbox = (INativeEditOutbox)store;
                var handler = new LibraryBatchHandlers(scope, store, new NativeLocalBatchPublisher(outbox, worker, new FailIfLegacyCalled()));
                var resumed = Accepted(await handler.HandleAsync(new ResumeLibraryBatchCommit(), new(request, Guid.NewGuid()), token));
                Assert.Equal((approvalOperation, 23L), (resumed.OperationId, resumed.CatalogRevision));
                var exactReplay = new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value));
                Assert.Equal(resumed, Accepted(await handler.HandleAsync(exactReplay, new(request, approvalOperation), token)));
                Assert.Equal(new[] { first.Key.OperationId, second.Key.OperationId }, worker.Applies.ToArray());

                foreach (var (agreement, recipient) in new[] { (DirectAgreement, DirectRecipient), (RegisteredAgreement, RegisteredRecipient) })
                {
                    Assert.Equal(2L, Accepted(await outbox.ReadNativeEditDeliveryPositionAsync(Library, agreement, Origin, token)));
                    var one = Assert.IsType<NativeEditDelivery>(Accepted(await outbox.ReadNativeEditDeliveryAsync(Library, agreement, Origin, recipient, 1, token)));
                    var two = Assert.IsType<NativeEditDelivery>(Accepted(await outbox.ReadNativeEditDeliveryAsync(Library, agreement, Origin, recipient, 2, token)));
                    Assert.Equal((first.Key.OperationId, 19L, "First approved title"), (one.Key.OperationId, one.AcceptedNativeRevision, one.Readback.Record?.Title));
                    Assert.Equal((second.Key.OperationId, 23L, "Second approved title"), (two.Key.OperationId, two.AcceptedNativeRevision, two.Readback.Record?.Title));
                }
                Assert.Equal(0L, Accepted(await outbox.ReadNativeEditDeliveryPositionAsync(Library, InactiveAgreement, Origin, token)));
                Assert.Equal(0L, Accepted(await outbox.ReadNativeEditDeliveryPositionAsync(Library, DirectAgreement, Guid.NewGuid(), token)));
                delivered = Assert.IsType<NativeEditDelivery>(Accepted(await outbox.ReadNativeEditDeliveryAsync(Library, DirectAgreement, Origin, DirectRecipient, 1, token)));
                var ack = new NativeEditDeliveryAcknowledgment(delivered.Key, DirectAgreement, DirectRecipient, 1, delivered.Approval.ApprovedIntentDigest, 34);
                Assert.IsType<Outcome<NativeEditDelivery>.Conflict>(await outbox.AcknowledgeNativeEditDeliveryAsync(ack with
                {
                    Key = delivered.Key with { OperationId = second.Key.OperationId }
                }, token));
                Assert.Equal(34L, Accepted(await outbox.AcknowledgeNativeEditDeliveryAsync(ack, token)).AcknowledgedNativeRevision);
                Assert.Equal(34L, Accepted(await outbox.AcknowledgeNativeEditDeliveryAsync(ack, token)).AcknowledgedNativeRevision);
                Assert.IsType<Outcome<NativeEditDelivery>.Conflict>(await outbox.AcknowledgeNativeEditDeliveryAsync(ack with { AcceptedNativeRevision = 35 }, token));

                var discarded = Edit(101, 44, "Private unapproved value");
                Accepted(await handler.StageAsync(new LibraryBatchChange.NativeMetadata(discarded), new(request, discarded.Key.OperationId), token));
                var draft = Accepted(await handler.HandleAsync(new GetLibraryBatchReview(), request, token));
                Accepted(await handler.HandleAsync(new RevertLibraryBatch(draft.Version), new(request, Guid.NewGuid()), token));
                Assert.Equal(2L, Accepted(await outbox.ReadNativeEditDeliveryPositionAsync(Library, DirectAgreement, Origin, token)));
                Assert.Equal(2, worker.Applies.Count);
            }

            using (var db = new LiteDatabase(path))
            {
                var outbox = db.GetCollection<BsonDocument>("native_edit_outbox");
                Assert.Equal(2, outbox.Count());
                var row = FindOutboxRow(outbox, first);
                Assert.Equal(new[] { "LibraryId", "OriginInstanceId", "OperationId" }, row["_id"].AsDocument.Keys.ToArray());
                Assert.Equal(review.Version.BatchId, row["BatchId"].AsGuid);
                Assert.Equal(review.ReviewId, row["ReviewId"].AsGuid);
                Assert.Equal(18L, row["ApprovedBaselineRevision"].AsInt64);
                VerifyOutboxTargets(db, row, first, review, approvalOperation);
                Assert.Empty(db.GetCollection<BsonDocument>("catalog_tracks").FindAll());
                var replicas = db.GetCollection<BsonDocument>("native_replica_bindings");
                var revoked = replicas.FindById(EnrollmentKey(DirectAgreement));
                revoked["State"] = "Revoked";
                Assert.True(replicas.Update(revoked));
            }
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var outbox = (INativeEditOutbox)store;
                Assert.IsType<Outcome<NativeEditDelivery?>.Invalid>(await outbox.ReadNativeEditDeliveryAsync(Library, DirectAgreement, Origin, DirectRecipient, 1, token));
                var other = Assert.IsType<NativeEditDelivery>(Accepted(await outbox.ReadNativeEditDeliveryAsync(Library, RegisteredAgreement, Origin, RegisteredRecipient, 1, token)));
                Assert.Null(other.AcknowledgedNativeRevision);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Resolves the durable outbox approval to one batch receipt and the same local native key that was updated.</summary>
    private static void VerifyOutboxTargets(LiteDatabase db, BsonDocument row, NativeApplyIntent expected, LibraryBatchReview review, Guid approval)
    {
        var identity = row["_id"].AsDocument;
        var intent = row["Intent"].AsDocument;
        var scopeKey = $"{Library:N}/{Origin:N}/{approval:N}";
        var nativeKey = new BsonDocument { ["LibraryId"] = Library, ["EntityKind"] = "Item", ["StableEntityId"] = expected.StableEntityId };
        var actualKey = new BsonDocument
        {
            ["LibraryId"] = identity["LibraryId"], ["EntityKind"] = ((NativeEntityKind)intent["Operation"].AsDocument["TargetKind"].AsInt32).ToString(),
            ["StableEntityId"] = row["StableEntityId"]
        };
        var receipt = Assert.IsType<BsonDocument>(db.GetCollection<BsonDocument>("library_batch_receipts").FindById(
            $"{identity["LibraryId"].AsGuid:N}/{identity["OriginInstanceId"].AsGuid:N}/{intent["ApprovalOperationId"].AsGuid:N}"));
        var mapping = Assert.IsType<BsonDocument>(db.GetCollection<BsonDocument>("native_entity_keys").FindById(actualKey));
        Verify(new("Desktop", "native_edit_outbox", new BsonDocument
        {
            ["_id"] = new BsonDocument { ["LibraryId"] = Library, ["OriginInstanceId"] = Origin, ["OperationId"] = expected.Key.OperationId },
            ["StableEntityId"] = expected.StableEntityId, ["ReviewId"] = review.ReviewId!.Value, ["BatchId"] = review.Version.BatchId,
            ["ApprovedBaselineRevision"] = 18L
        }, [new("desktopBatchReceipt", scopeKey), new("desktopNativeKey", nativeKey)]),
            new("Desktop", "native_edit_outbox", row, [new("desktopBatchReceipt", receipt["_id"]), new("desktopNativeKey", mapping["_id"])]));
        Assert.Equal("Commit", receipt["Kind"].AsString);
        Assert.Equal(Catalog, mapping["LocalCatalogId"].AsGuid);
        Assert.Equal(19L, mapping["LastObservedRevision"].AsInt64);
        Assert.Equal(NativeApprovalDigest.Compute(expected), intent["ApprovedIntentDigest"].AsString);
        Assert.Equal("Deliverable", row["DeliveryState"].AsDocument["State"].AsString);
    }

    /// <summary>Creates exact configured native mappings and approved direct and registered-host fixture scopes.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind scopes native outbox delivery to currently approved recipients.</remarks>
    private static async Task SeedNativeOutboxBinding(string path, string root, NativeApplyIntent first, NativeApplyIntent second, CancellationToken token)
    {
        var profile = Guid.NewGuid();
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
        {
            var bindings = (INativeLibraryBindingStore)store;
            Accepted(await bindings.SaveNativeLibraryBindingAsync(new(profile, Library, Catalog, Path.Combine(root, "config.yaml"),
                Path.Combine(root, "beets.db"), root, Digest(1), null, 0), 0, token));
            Accepted(await bindings.SaveNativeEntityKeysAsync(profile, 1, new[] { first, second }.Select(edit => new NativeEntityKeyUpdate(
                new(Library, edit.TargetKind, edit.StableEntityId, Catalog, edit.Before!.NativeKey, edit.ExpectedNativeRevision!.Value,
                    edit.Before.IdentityDigest), null)).ToImmutableArray(), token));
        }
        using var db = new LiteDatabase(path);
        var replicas = db.GetCollection<BsonDocument>("native_replica_bindings");
        foreach (var (agreement, peer, route, state) in new[]
        {
            (DirectAgreement, DirectRecipient, "Direct", "Active"), (RegisteredAgreement, RegisteredRecipient, "RegisteredHost", "Active"),
            (InactiveAgreement, Guid.NewGuid(), "Direct", "Revoked")
        })
            replicas.Insert(new BsonDocument
            {
                ["_id"] = EnrollmentKey(agreement), ["LocalCatalogId"] = Catalog, ["PeerInstanceId"] = peer, ["Transport"] = route,
                ["ApprovedScopeDigest"] = Digest(2), ["ApprovalRevision"] = 1L, ["State"] = state
            });
    }

    /// <summary>Builds the exact typed local-only metadata edit for a seeded native Item.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-review retains the approved before and after values and expected owning revision.</remarks>
    private static NativeApplyIntent Edit(long nativeKey, long revision, string title)
    {
        var before = new NativeEntityRecord(NativeEntityKind.Item, nativeKey, "Before", "Artist", "Album", "Artist", null,
            $"music/{nativeKey}.flac", "Genre", 2000, 1, 1, 60, Digest(checked((byte)nativeKey)), []);
        return new(1, new(Library, DirectAgreement, Origin, Guid.NewGuid()), Catalog, NativeEntityKind.Item, Guid.NewGuid(),
            before, before with { Title = title }, null, revision);
    }

    /// <summary>Reconstructs the exact outbox key without using the production codec.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities checks the durable ordered identity.</remarks>
    private static BsonDocument FindOutboxRow(ILiteCollection<BsonDocument> rows, NativeApplyIntent edit) => rows.FindById(new BsonDocument
    {
        ["LibraryId"] = Library, ["OriginInstanceId"] = Origin, ["OperationId"] = edit.Key.OperationId
    });

    /// <summary>Reconstructs a pinned fixture recipient binding key.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities checks the library and agreement boundary.</remarks>
    private static BsonDocument EnrollmentKey(Guid agreement) => new() { ["LibraryId"] = Library, ["AgreementId"] = agreement };

    private static string Digest(byte value) => Convert.ToHexString(SHA256.HashData([value]));
    private static T Accepted<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    private sealed class FailIfLegacyCalled : IApprovedLibraryBatchPublisher
    {
        public Task<Outcome<LibraryBatchCommitReceipt>> PublishAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid operationId,
            CancellationToken token) => throw new InvalidOperationException("A native edit tried to use the legacy publisher.");
    }

    /// <summary>Provides independent exact worker observations and one lost apply response from the owning adapter boundary.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind exercises production reopen logic against independently retained worker effects.</remarks>
    private sealed class OwningWorker(Guid lostResponseFor) : INativeLibraryWorker
    {
        private readonly Dictionary<NativeReplicaOperationKey, NativeMutationReadback> effects = [];
        internal List<Guid> Applies { get; } = [];

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            var approval = request.Approval!;
            var intent = approval.Intent;
            if (request.Operation == NativeWorkerOperation.ReadOutcome)
                return Task.FromResult(effects.TryGetValue(intent.Key, out var stored) ? new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: stored) :
                    new NativeWorkerReply(NativeWorkerStatus.Pending));
            Assert.Equal(NativeWorkerOperation.Apply, request.Operation);
            Applies.Add(intent.Key.OperationId);
            var record = intent.Accepted!;
            var accepted = new NativeMutationReadback(record.NativeKey, record.Kind, record, false, intent.Key, approval.ApprovedIntentDigest);
            effects.Add(intent.Key, accepted);
            return Task.FromResult(intent.Key.OperationId == lostResponseFor ? new NativeWorkerReply(NativeWorkerStatus.Unavailable, "lost-response") :
                new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: accepted));
        }
    }
}
