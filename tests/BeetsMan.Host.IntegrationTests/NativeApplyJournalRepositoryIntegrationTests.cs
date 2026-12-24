using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.NativeReplicaAssertions;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Binds scoped prepared approval, independent attribution, progress and conflict readback to both owning LiteDB journals.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TEST-LIBRARYREPLICA-001#ac-mock-then-bind verify durable storage using the approved native recovery inputs.</remarks>
public sealed class NativeApplyJournalRepositoryIntegrationTests
{
    private static readonly ScopedRecoveryKey Scope = new(Guid.Parse("077dffcf-6e3a-455d-b6e2-90db5298b674"),
        Guid.Parse("e6a8e6f0-d102-48b8-945f-99f2b9c382da"), Guid.Parse("e4a05375-819e-4d3c-bb57-b443b1084d18"),
        Guid.Parse("14415ecd-732b-47bd-8ac2-ec5b1e080641"));
    private static readonly Guid Catalog = Guid.Parse("94d0544a-5a0a-43b6-8755-6e0469e549ba");
    private static readonly Guid Item = Guid.Parse("fbfff84e-38eb-42d1-b200-4d14ea7f674a");
    private static readonly Guid Recipient = Guid.Parse("20dcaeae-02ee-48bd-a491-026bacf079f9");
    private static readonly Guid ForeignAgreement = Guid.Parse("fb2a7ad0-3ec7-4625-9aaa-a388efd76bff");
    private static readonly ScopedMediaIdentity FileIdentity = new(Guid.Parse("cfe17921-b67a-4837-804a-d6cdc128d232"),
        "approved/track.flac", "verified-sha256");

    /// <summary>Rejects stale scope and same-value foreign attribution before committing and replaying verified progress.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation binds typed unsupported and conflicting owner evidence to the production journal.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JournalRejectsForeignAttributionAndReopensExactCommittedOutcome(bool isHost)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new JournalFixture(isHost);
        using (var owner = fixture.Open())
        {
            var stale = fixture.Approval.Intent with { ExpectedNativeRevision = 17 };
            Assert.Equal("native-apply-owner-revision-changed", (await owner.PrepareAsync(Approve(stale), token)).Code);
            Assert.Null((await owner.ReadAsync(fixture.Key, token)).Record);
            Assert.Equal(NativeApplyState.Prepared, Accepted(await owner.PrepareAsync(fixture.Approval, token)).State);
        }
        using (var owner = fixture.Open())
        {
            var prepared = Accepted(await owner.ReadAsync(fixture.Key, token));
            Assert.Equal(18L, prepared.Approval.Intent.ExpectedNativeRevision);
            Assert.Equal(fixture.Approval.ApprovedIntentDigest, NativeApprovalDigest.Compute(prepared.Approval.Intent));
            var unattributed = fixture.Verification with
            {
                Mutation = fixture.Verification.Mutation with { OwningOperation = null, OwningApprovalDigest = null }
            };
            Assert.Equal("native-apply-attribution-unavailable", (await owner.CommitAsync(unattributed, fixture.Checkpoint, token)).Code);
            var foreign = fixture.Verification with { Mutation = fixture.Verification.Mutation with { OwningOperation = fixture.ForeignKey } };
            Assert.Equal("native-apply-attribution-conflict", (await owner.CommitAsync(foreign, fixture.Checkpoint, token)).Code);
            var wrongFile = fixture.Verification with { File = fixture.Verification.File! with { RelativePath = "unrelated/track.flac" } };
            Assert.Equal("native-apply-readback-invalid", (await owner.CommitAsync(wrongFile, fixture.Checkpoint, token)).Code);
            var wrongRoute = fixture.Checkpoint with { Route = isHost ? NativeApplyRoute.RegisteredHost : NativeApplyRoute.HostPublication };
            Assert.Equal("native-apply-checkpoint-conflict", (await owner.CommitAsync(fixture.Verification, wrongRoute, token)).Code);
        }
        fixture.AssertNoProgress();
        fixture.AssertMappedRevision(18);
        fixture.ChangeMappedRevision(19);
        using (var owner = fixture.Open())
        {
            Assert.Equal(NativeApplyState.Prepared, Accepted(await owner.PrepareAsync(fixture.Approval, token)).State);
            Assert.Equal("native-apply-owner-revision-changed", (await owner.CommitAsync(fixture.Verification, fixture.Checkpoint, token)).Code);
        }
        fixture.AssertNoProgress();
        fixture.ChangeMappedRevision(18);
        using (var owner = fixture.Open())
            Assert.Equal(NativeApplyState.Applied, Accepted(await owner.CommitAsync(fixture.Verification, fixture.Checkpoint, token)).State);
        fixture.AssertMappedRevision(19);
        fixture.ChangeMappedRevision(20);
        using (var owner = fixture.Open())
        {
            var reopened = Accepted(await owner.ReadAsync(fixture.Key, token));
            Assert.Equal(NativeApplyState.Applied, reopened.State);
            Assert.Equal(fixture.Key, reopened.Verification?.Mutation.OwningOperation);
            Assert.Equal(fixture.Approval.ApprovedIntentDigest, reopened.Verification?.Mutation.OwningApprovalDigest);
            Assert.Equal(fixture.Checkpoint, reopened.Checkpoint);
            Assert.Equal(NativeApplyState.Applied, Accepted(await owner.CommitAsync(fixture.Verification, fixture.Checkpoint, token)).State);
        }
        fixture.AssertMappedRevision(20);
        fixture.AssertCommittedGeometry();
    }

    /// <summary>Commits the independently assigned native key and keeps the mapping reserved after verified removal.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories prevents a reused native key from aliasing a different approved recording.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JournalAcceptsAssignedNativeKeyAndReservesItAfterVerifiedRemoval(bool isHost)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new JournalFixture(isHost);
        var creation = fixture.Approval.Intent with
        {
            StableEntityId = Guid.NewGuid(), ExpectedNativeRevision = null, Before = null, FileEffect = null,
            Accepted = fixture.Approval.Intent.Accepted! with { NativeKey = 0, IdentityDigest = string.Empty }
        };
        var approval = Approve(creation);
        var observed = creation.Accepted! with { NativeKey = 91, IdentityDigest = Hash("new actual native identity"),
            Fields = [new("added", NativeFieldKind.Decimal, "193.25"), new("mtime", NativeFieldKind.Decimal, "0")] };
        var verified = new NativeApplyVerification(creation.Key, approval.ApprovedIntentDigest,
            new(observed.NativeKey, observed.Kind, observed, false, creation.Key, approval.ApprovedIntentDigest));
        using (var owner = fixture.Open())
        {
            Assert.Equal(NativeApplyState.Prepared, Accepted(await owner.PrepareAsync(approval, token)).State);
            Assert.Equal(NativeApplyState.Applied, Accepted(await owner.CommitAsync(verified, fixture.Checkpoint, token)).State);
        }
        fixture.AssertNativeMapping(creation.StableEntityId, observed, 1);

        var removal = creation with
        {
            Key = creation.Key with { OperationId = Guid.NewGuid() }, Before = observed, Accepted = null, ExpectedNativeRevision = 1
        };
        var removalApproval = Approve(removal);
        var removalReadback = new NativeApplyVerification(removal.Key, removalApproval.ApprovedIntentDigest,
            new(observed.NativeKey, observed.Kind, null, true, removal.Key, removalApproval.ApprovedIntentDigest));
        using (var owner = fixture.Open())
        {
            Assert.Equal(NativeApplyState.Prepared, Accepted(await owner.PrepareAsync(removalApproval, token)).State);
            Assert.Equal(NativeApplyState.Applied, Accepted(await owner.CommitAsync(removalReadback,
                fixture.Checkpoint with { ExpectedPosition = 1, Position = 2 }, token)).State);
        }
        fixture.AssertNativeMapping(creation.StableEntityId, observed, 2);

        var duplicate = creation with { Key = creation.Key with { OperationId = Guid.NewGuid() }, StableEntityId = Guid.NewGuid() };
        var duplicateApproval = Approve(duplicate);
        var duplicateReadback = new NativeApplyVerification(duplicate.Key, duplicateApproval.ApprovedIntentDigest,
            new(observed.NativeKey, observed.Kind, observed with { IdentityDigest = Hash("reused native row") }, false,
                duplicate.Key, duplicateApproval.ApprovedIntentDigest));
        using (var owner = fixture.Open())
        {
            Assert.Equal(NativeApplyState.Prepared, Accepted(await owner.PrepareAsync(duplicateApproval, token)).State);
            Assert.Equal("native-apply-owner-key-conflict", (await owner.CommitAsync(duplicateReadback,
                fixture.Checkpoint with { ExpectedPosition = 2, Position = 3 }, token)).Code);
            Assert.Equal(NativeApplyState.Prepared, Accepted(await owner.ReadAsync(duplicate.Key, token)).State);
        }
        fixture.AssertNativeMapping(creation.StableEntityId, observed, 2);
        fixture.AssertNativeMapping(duplicate.StableEntityId, null, null);
    }

    /// <summary>Reopens both persisted conflict variants and rejects malformed approval versions without advancing progress.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserve exact scoped competing values.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JournalReopensConflictWithBothVariantsAndRejectsUnknownApprovalVersion(bool isHost)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new JournalFixture(isHost);
        var competingKey = fixture.Key with { OriginInstanceId = Recipient, OperationId = Guid.NewGuid() };
        var competing = fixture.Verification.Mutation with
        {
            OwningOperation = competingKey, OwningApprovalDigest = Hash("competing approval"),
            Record = fixture.Verification.Mutation.Record! with { Title = "External edit" }
        };
        var conflict = new NativeApplyConflict(fixture.Key, Guid.NewGuid(), fixture.Approval.ApprovedIntentDigest, competingKey,
            competing, fixture.Verification.File! with { Operation = competingKey }, 18, 19);
        using (var owner = fixture.Open())
        {
            Assert.Equal(NativeApplyState.Prepared, Accepted(await owner.PrepareAsync(fixture.Approval, token)).State);
            Assert.Equal(NativeApplyState.Conflict, Accepted(await owner.HoldConflictAsync(conflict, token)).State);
        }
        using (var owner = fixture.Open())
        {
            var reopened = Accepted(await owner.ReadAsync(fixture.Key, token));
            Assert.Equal(NativeApplyState.Conflict, reopened.State);
            Assert.Equal((18L, 19L), (reopened.Conflict?.ExpectedNativeRevision ?? 0, reopened.Conflict?.ObservedNativeRevision ?? 0));
            Assert.Equal(competingKey, reopened.Conflict?.ObservedNative?.OwningOperation);
            Assert.Equal("External edit", reopened.Conflict?.ObservedNative?.Record?.Title);
            Assert.Equal("Reviewed", reopened.Approval.Intent.Accepted?.Title);
            Assert.Equal(competingKey, reopened.Conflict?.ObservedFile?.Operation);
            Assert.Equal("native-apply-conflict-held", (await owner.CommitAsync(fixture.Verification, fixture.Checkpoint, token)).Code);
        }
        fixture.AssertNoProgress();
        fixture.AssertConflictGeometry(conflict);
        fixture.OverrideApprovalVersion();
        using (var owner = fixture.Open())
            Assert.Equal("native-apply-approval-unreadable", (await owner.ReadAsync(fixture.Key, token)).Code);
        fixture.AssertNoProgress();
    }

    /// <summary>Asserts the typed owner returned a durable accepted journal state.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind observes the owning repository result after each restart.</remarks>
    private static NativeApplyRecord Accepted(JournalResult result)
    {
        Assert.Null(result.Code);
        return Assert.IsType<NativeApplyRecord>(result.Record);
    }

    /// <summary>Hashes the fixture's exact held native or file content.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes competing material and checked physical effects.</remarks>
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>Builds an immutable approval from its actual typed scope and preconditions.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract verifies the complete approval instead of assigning an unrelated fingerprint.</remarks>
    private static NativeApprovedOperation Approve(NativeApplyIntent intent) => new(intent, NativeApprovalDigest.Compute(intent));

    private sealed record JournalResult(NativeApplyRecord? Record, string? Code = null);

    /// <summary>Normalizes the two result wrappers while invoking the real role-owned repositories.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind runs the exact prepared, verified and conflicting bodies through each owner.</remarks>
    private sealed class JournalOwner(string path, bool isHost) : IDisposable
    {
        private readonly LiteDbHostPlaylistStore? host = isHost ? LiteDbHostPlaylistStore.Open(path, allowCreate: false) : null;
        private readonly LiteDbDesktopPlaylistStore? desktop = isHost ? null : LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);

        internal async Task<JournalResult> ReadAsync(NativeReplicaOperationKey key, CancellationToken token) => host is not null
            ? Observe(await host.ReadNativeApplyAsync(key, token)) : Observe(await desktop!.ReadNativeApplyAsync(key, token));

        internal async Task<JournalResult> PrepareAsync(NativeApprovedOperation approval, CancellationToken token) => host is not null
            ? Observe(await host.PrepareNativeApplyAsync(approval, token)) : Observe(await desktop!.PrepareNativeApplyAsync(approval, token));

        internal async Task<JournalResult> CommitAsync(NativeApplyVerification verification, NativeApplyCheckpoint checkpoint,
            CancellationToken token) => host is not null ? Observe(await host.CommitNativeApplyAsync(verification, checkpoint, token))
                : Observe(await desktop!.CommitNativeApplyAsync(verification, checkpoint, token));

        internal async Task<JournalResult> HoldConflictAsync(NativeApplyConflict conflict, CancellationToken token) => host is not null
            ? Observe(await host.HoldNativeApplyConflictAsync(conflict, token)) : Observe(await desktop!.HoldNativeApplyConflictAsync(conflict, token));

        public void Dispose() { host?.Dispose(); desktop?.Dispose(); }

        private static JournalResult Observe<T>(HostOutcome<T> result) => result switch
        {
            HostOutcome<T>.Success success => new(success.Value is NativeApplyRecord record ? record : null),
            HostOutcome<T>.Rejected rejected => new(null, rejected.Code),
            HostOutcome<T>.Unavailable unavailable => new(null, unavailable.Code),
            _ => throw new InvalidOperationException($"Unexpected Host journal result {result}")
        };

        private static JournalResult Observe<T>(Outcome<T> result) => result switch
        {
            Outcome<T>.Success success => new(success.Value is NativeApplyRecord record ? record : null),
            Outcome<T>.Invalid invalid => new(null, Assert.Single(invalid.Issues).Code),
            Outcome<T>.Conflict conflict => new(null, conflict.Code),
            Outcome<T>.DependencyFailure dependency => new(null, dependency.Code),
            _ => throw new InvalidOperationException($"Unexpected Desktop journal result {result}")
        };
    }

    /// <summary>Seeds an independent scoped native mapping and inspects reopened owning document geometry.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities checks exact typed keys and observations outside the repository response.</remarks>
    private sealed class JournalFixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-journal-binding-");
        private readonly string path;
        private readonly bool isHost;
        private readonly string revisionField;
        private readonly BsonDocument mappingKey;
        internal NativeReplicaOperationKey Key { get; } = new(Scope.Library, Scope.Agreement, Scope.Origin, Scope.Operation);
        internal NativeReplicaOperationKey ForeignKey => Key with { AgreementId = ForeignAgreement };
        internal NativeApprovedOperation Approval { get; }
        internal NativeApplyVerification Verification { get; }
        internal NativeApplyCheckpoint Checkpoint { get; }

        internal JournalFixture(bool isHost)
        {
            this.isHost = isHost;
            revisionField = isHost ? "PublishedRevision" : "LastObservedRevision";
            path = Path.Combine(root.FullName, "application.db");
            var kind = isHost ? NativeEntityKind.Album : NativeEntityKind.Item;
            var scenario = new ScopedRecoveryIntent(Scope, Catalog, Item, kind.ToString(), isHost ? 82 : 19,
                18, "Before", "Reviewed", FileIdentity, Hash("original audio"), Hash("approved audio"), "approved audio");
            var before = new NativeEntityRecord(kind, scenario.NativeId, scenario.Before, "Artist", "Album", "Artist", null,
                kind == NativeEntityKind.Item ? scenario.Media.RelativePath : null, "Genre", 2000, 1, 1, 60, Hash(scenario.Before), []);
            var after = before with { Title = scenario.Accepted };
            var size = Encoding.UTF8.GetByteCount(scenario.MediaContent);
            Approval = Approve(new(1, Key, scenario.Catalog, kind, scenario.Entity, before, after,
                new(scenario.Media.FileId, scenario.Media.RelativePath, scenario.BeforeMediaDigest, scenario.AfterMediaDigest, size), scenario.ExpectedRevision));
            Verification = new(Key, Approval.ApprovedIntentDigest, new(scenario.NativeId, kind, after, false, Key, Approval.ApprovedIntentDigest),
                new(Key, scenario.Media.FileId, scenario.Media.RelativePath, scenario.AfterMediaDigest, size));
            Checkpoint = new(isHost ? NativeApplyRoute.HostPublication : NativeApplyRoute.RegisteredHost, Recipient, null, 0, 1);
            mappingKey = new() { ["LibraryId"] = Scope.Library, ["EntityKind"] = kind.ToString(), ["StableEntityId"] = Item };
            using (isHost ? (IDisposable)LiteDbHostPlaylistStore.Open(path, allowCreate: true) : LiteDbDesktopPlaylistStore.Open(path, allowCreate: true)) { }
            using var db = new LiteDatabase(path);
            var mapping = new BsonDocument(mappingKey)
            {
                ["_id"] = mappingKey, ["NativeKey"] = scenario.NativeId, [revisionField] = scenario.ExpectedRevision, ["NativeIdentityDigest"] = before.IdentityDigest
            };
            if (!isHost)
            {
                mapping["LocalCatalogId"] = Catalog;
                db.GetCollection<BsonDocument>("native_library_bindings").Insert(new BsonDocument
                {
                    ["_id"] = Guid.NewGuid(), ["LibraryId"] = Scope.Library, ["LocalCatalogId"] = Catalog,
                    ["ConfigPath"] = Path.Combine(root.FullName, "config.yaml"), ["CatalogPath"] = Path.Combine(root.FullName, "beets.db"),
                    ["MusicRoot"] = root.FullName, ["CapabilityDigest"] = Hash("adapter"), ["Revision"] = 1L
                });
            }
            db.GetCollection<BsonDocument>("native_entity_keys").Insert(mapping);
        }

        internal JournalOwner Open() => new(path, isHost);

        internal void ChangeMappedRevision(long revision)
        {
            using var db = new LiteDatabase(path);
            var table = db.GetCollection<BsonDocument>("native_entity_keys");
            var row = table.FindById(mappingKey);
            row[revisionField] = revision;
            Assert.True(table.Update(row));
        }

        internal void AssertMappedRevision(long expected)
        {
            using var db = new LiteDatabase(path);
            var row = db.GetCollection<BsonDocument>("native_entity_keys").FindById(mappingKey);
            Assert.True(row[revisionField].IsInt64);
            Assert.Equal(expected, row[revisionField].AsInt64);
        }

        internal void AssertNativeMapping(Guid stable, NativeEntityRecord? expected, long? expectedRevision)
        {
            using var db = new LiteDatabase(path);
            var key = new BsonDocument(mappingKey) { ["StableEntityId"] = stable };
            var row = db.GetCollection<BsonDocument>("native_entity_keys").FindById(key);
            if (expected is null)
            {
                Assert.Null(row);
                return;
            }
            Assert.NotNull(row);
            Assert.Equal((expected.NativeKey, expected.IdentityDigest, expectedRevision),
                (row["NativeKey"].AsInt64, row["NativeIdentityDigest"].AsString, (long?)row[revisionField].AsInt64));
        }

        internal void AssertNoProgress()
        {
            using var db = new LiteDatabase(path);
            Assert.True(Assert.Single(db.GetCollection<BsonDocument>("native_apply_journal").FindAll())["VerifiedOutcome"].IsNull);
            Assert.Empty(db.GetCollection<BsonDocument>(isHost ? "operation_receipts" : "sync_checkpoints").FindAll());
        }

        internal void AssertCommittedGeometry()
        {
            using var db = new LiteDatabase(path);
            var row = Assert.Single(db.GetCollection<BsonDocument>("native_apply_journal").FindAll());
            Assert.Equal(new[] { "LibraryId", "AgreementId", "OriginInstanceId", "OperationId" }, row["_id"].AsDocument.Keys.ToArray());
            var intent = row["ApprovedIntent"].AsDocument;
            Assert.True(intent["ExpectedNativeRevision"].IsInt64);
            Assert.Equal(18L, intent["ExpectedNativeRevision"].AsInt64);
            Assert.Equal(Approval.ApprovedIntentDigest, row["ApprovedIntentDigest"].AsString);
            var verified = row["VerifiedOutcome"].AsDocument;
            var mutation = verified["Mutation"].AsDocument;
            Assert.Equal(Key.AgreementId, mutation["OwningOperation"].AsDocument["AgreementId"].AsGuid);
            Assert.Equal(Approval.ApprovedIntentDigest, mutation["OwningApprovalDigest"].AsString);
            Assert.Equal(FileIdentity.FileId, verified["File"].AsDocument["FileId"].AsGuid);
            Assert.Equal(1L, verified["Checkpoint"].AsDocument["Position"].AsInt64);
            if (isHost)
            {
                var receipt = Assert.Single(db.GetCollection<BsonDocument>("operation_receipts").FindAll());
                Assert.Equal((Key.LibraryId, Key.AgreementId, Key.OperationId),
                    (receipt["LibraryId"].AsGuid, receipt["AgreementId"].AsGuid, receipt["OperationId"].AsGuid));
                Assert.Equal(verified, receipt["Receipt"].AsDocument["Result"].AsDocument);
            }
            else
            {
                var progress = Assert.Single(db.GetCollection<BsonDocument>("sync_checkpoints").FindAll());
                Assert.Equal(Recipient, progress["OriginInstanceId"].AsGuid);
                Assert.Equal(1L, progress["AppliedRevision"].AsInt64);
            }
        }

        internal void AssertConflictGeometry(NativeApplyConflict conflict)
        {
            using var db = new LiteDatabase(path);
            var row = Assert.Single(db.GetCollection<BsonDocument>("native_edit_conflicts").FindAll());
            Assert.Equal(new[] { "LibraryId", "AgreementId", "ConflictId" }, row["_id"].AsDocument.Keys.ToArray());
            Assert.Equal(conflict.ConflictId, row["ConflictId"].AsGuid);
            Assert.Equal(new[] { (conflict.Operation.OriginInstanceId, conflict.Operation.OperationId),
                (conflict.CompetingOperation!.OriginInstanceId, conflict.CompetingOperation.OperationId) }, row["CompetingOperations"].AsArray
                .Select(value => (value.AsDocument["OriginInstanceId"].AsGuid, value.AsDocument["OperationId"].AsGuid)).ToArray());
            Assert.Equal(new long[] { 18, 19 }, row["BothNativeRevisions"].AsArray.Select(value => value.AsInt64).ToArray());
            Assert.Equal(new[] { "Reviewed", "External edit" }, row[isHost ? "NativeValues" : "BothValues"].AsArray
                .Select(value => value.AsDocument["Title"].AsString).ToArray());
        }

        internal void OverrideApprovalVersion()
        {
            using var db = new LiteDatabase(path);
            var table = db.GetCollection<BsonDocument>("native_apply_journal");
            var row = Assert.Single(table.FindAll());
            row["ApprovedIntentVersion"] = 2;
            row["ApprovedIntent"] = "future-version-format";
            Assert.True(table.Update(row));
        }

        public void Dispose() => root.Delete(recursive: true);
    }
}
