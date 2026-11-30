using System.Collections.Immutable;
using System.Globalization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Persists committed operations, immutable receipts and receive effects on the desktop write lane.</summary>
/// <remarks>2026-11-29: Bind FR-PEERSYNC-001#ac-committed-records to the LiteDB baseline and origin checkpoints.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string DirectChanges = "direct_peer_changes";
    private const string DirectReceipts = "direct_peer_receipts";

    /// <inheritdoc />
    Task<Outcome<TResult>> IWriteUnitOfWork<IDirectPeerRecordRepository>.ExecuteAsync<TResult>(
        Func<IDirectPeerRecordRepository, Outcome<TResult>> write, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(write);
        return OnLaneAsync(() => TransactPeerAgreement(write, token), token);
    }

    /// <summary>Looks up direct editions by operation identity, record history, or authored stream.</summary>
    private static void EnsureDirectRecordIndexes(ILiteDatabase db)
    {
        var changes = db.GetCollection<BsonDocument>(DirectChanges);
        changes.EnsureIndex("VersionKey", unique: true);
        changes.EnsureIndex("RecordKey");
        changes.EnsureIndex("AuthorKey");
        changes.EnsureIndex("AgreementId");
        db.GetCollection<BsonDocument>(DirectReceipts).EnsureIndex("AgreementId");
        db.GetCollection<BsonDocument>("direct_peer_snapshot_rows").EnsureIndex("AgreementId");
    }

    /// <summary>Includes a published standalone rating in every active agreement for the committed source catalog.</summary>
    /// <remarks>2026-11-29: Append only after the actual library commit for FR-PEERSYNC-001#ac-committed-records.</remarks>
    /// <remarks>2026-11-30: Reuse committed catalog publication across record kinds for FR-PEERSYNC-001#ac-committed-records.</remarks>
    private Outcome<TResult>? RecordDirectTrackCommit<TResult>(Guid catalog, Guid rootOperation, BsonDocument row) =>
        RecordDirectCatalogCommit<TResult>(catalog, rootOperation,
            new(CatalogEntityKind.Track, CatalogEntityOperation.Upsert, ReadPeerId(row["_id"]),
                DirectPeerAgreements.ReadBaselineEntity(CatalogEntityKind.Track, row)));

    /// <summary>Appends a committed library change within its transaction for every agreement that includes its record kind.</summary>
    /// <param name="catalog">The source library identity.</param>
    /// <param name="rootOperation">The command identity from which the journal derives each peer operation.</param>
    /// <param name="change">The resulting committed record or deletion.</param>
    /// <typeparam name="TResult">The result of the originating write.</typeparam>
    /// <returns>A failure requiring rollback, or null when publication succeeded or no agreement applies.</returns>
    /// <remarks>2026-11-30: Enforce agreement scope for FR-PEERSYNC-001#ac-committed-records.</remarks>
    private Outcome<TResult>? RecordDirectCatalogCommit<TResult>(Guid catalog, Guid rootOperation, CatalogFeedChange change)
    {
        var identity = database.GetCollection<BsonDocument>("direct_peer_identity").FindById("device");
        if (identity is null)
            return null;
        var repository = new DirectPeerAgreements(database);
        try
        {
            var local = ReadDirectIdentity(identity).Identity;
            foreach (var agreement in repository.List())
            {
                var transcript = agreement.Transcript;
                if (!agreement.IsActive || transcript.Terms.BaselineSourceId != local.InstanceId || transcript.Terms.LibraryId != catalog ||
                    !DirectPeerBaselineProtocol.Allowed(change.Kind, transcript.Terms.RecordKinds) ||
                    repository.ReadBaseline(transcript.ProposalId) is not { Manifest: not null, Job.Request.CatalogChoice: DirectPeerCatalogChoice.UseSourceCatalog })
                    continue;
                var appended = DirectPeerRecordJournal.AppendInTransaction(repository, transcript.ProposalId, local, rootOperation, change);
                if (appended is Outcome<DirectPeerRecordOperation>.Conflict conflict)
                    return new Outcome<TResult>.Conflict(conflict.Code, conflict.ActualRevision);
                if (appended is Outcome<DirectPeerRecordOperation>.Invalid invalid)
                    return new Outcome<TResult>.Invalid(invalid.Issues);
                if (appended is not Outcome<DirectPeerRecordOperation>.Success)
                    return new Outcome<TResult>.DependencyFailure("direct-peer-local-commit-unavailable", true);
            }
            return null;
        }
        catch (InvalidDataException) { return new Outcome<TResult>.DependencyFailure("direct-peer-store-invalid", false); }
        finally { repository.Close(); }
    }

    private sealed partial class DirectPeerAgreements
    {
        /// <inheritdoc />
        public DirectPeerVersion? FindBaselineVersion(DirectPeerBaselineManifest manifest, DirectPeerRecordKey record)
        {
            Check();
            var match = database.GetCollection<BsonDocument>(BaselineRows).FindOne(Query.And(Query.EQ("RecordId", record.RecordId),
                Query.EQ("AgreementId", manifest.AgreementId), Query.EQ("SnapshotId", manifest.SnapshotId), Query.EQ("Kind", (int)record.Kind)));
            if (match is null)
                return null;
            var terms = Find(manifest.AgreementId)?.Transcript.Terms ?? throw InvalidRecord();
            var row = FindBaselineRow(manifest, match["Offset"].AsInt32, terms.RecordKinds) ?? throw InvalidRecord();
            return DirectPeerRecordProtocol.BaselineVersion(manifest, row.Record.Change);
        }

        /// <inheritdoc />
        public IReadOnlyList<DirectPeerRecordOperation> ListVersions(DirectPeerBaselineManifest manifest, DirectPeerRecordKey record)
        {
            Check();
            return [.. ChangeTable().Find(Query.EQ("RecordKey", RecordKey(manifest.AgreementId, manifest.SnapshotId, record))).Select(ReadOperation)];
        }

        /// <inheritdoc />
        public DirectPeerRecordOperation? FindOperation(Guid agreement, DirectPeerVersionId version)
        {
            Check();
            return ChangeTable().FindOne(Query.EQ("VersionKey", VersionKey(agreement, version))) is { } row ? ReadOperation(row) : null;
        }

        /// <inheritdoc />
        public DirectPeerRecordReceipt? FindReceipt(Guid agreement, DirectPeerVersionId version)
        {
            Check();
            var row = database.GetCollection<BsonDocument>(DirectReceipts).FindById(VersionKey(agreement, version));
            if (row is null)
                return null;
            var receipt = new DirectPeerRecordReceipt(ReadPeerId(row["AgreementId"]), ReadPeerId(row["LibraryId"]), ReadPeerId(row["SnapshotId"]),
                new(ReadPeerId(row["OriginInstanceId"]), ReadPeerId(row["OperationId"])), ReadRecordKey(row), row["Sequence"].AsInt64,
                row["PayloadDigest"].AsString, row["Result"].IsNull ? null : row["Result"].AsString);
            var operation = FindOperation(agreement, version);
            if (receipt.AgreementId != agreement || receipt.Version != version || operation is null || receipt.Record != operation.Record ||
                receipt.LibraryId != operation.LibraryId || receipt.SnapshotId != operation.SnapshotId || receipt.Sequence != operation.Sequence ||
                !string.Equals(receipt.PayloadDigest, operation.PayloadDigest, StringComparison.Ordinal) ||
                !string.Equals(row["Effect"].AsString, receipt.ConflictId is null ? "Applied" : "ConflictStored", StringComparison.Ordinal))
                throw InvalidRecord();
            return receipt;
        }

        /// <inheritdoc />
        public long AuthoredThrough(Guid agreement, Guid origin)
        {
            Check();
            return ChangeTable().Find(Query.EQ("AuthorKey", CheckpointKey(agreement, origin))).Select(row => row["Sequence"].AsInt64).DefaultIfEmpty().Max();
        }

        /// <inheritdoc />
        public ImmutableArray<DirectPeerRecordOperation> ReadAuthored(Guid agreement, Guid origin, long after, long upper, int limit)
        {
            Check();
            var rows = ChangeTable().Find(Query.And(Query.EQ("AuthorKey", CheckpointKey(agreement, origin)), Query.GT("Sequence", after), Query.LTE("Sequence", upper)));
            return [.. rows.OrderBy(row => row["Sequence"].AsInt64).Take(limit).Select(ReadOperation)];
        }

        /// <inheritdoc />
        public void AddOperation(DirectPeerRecordOperation operation, bool authoredHere)
        {
            Check();
            var id = operation.Version;
            ChangeTable().Insert(new BsonDocument
            {
                ["_id"] = ChangeKey(operation.AgreementId, id.OriginId, operation.Sequence), ["AgreementId"] = operation.AgreementId,
                ["SnapshotId"] = operation.SnapshotId, ["LibraryId"] = operation.LibraryId, ["RootOperationId"] = operation.RootOperationId,
                ["OriginInstanceId"] = id.OriginId, ["OperationId"] = id.OperationId, ["Sequence"] = operation.Sequence,
                ["VersionKey"] = VersionKey(operation.AgreementId, id), ["RecordKey"] = RecordKey(operation.AgreementId, operation.SnapshotId, operation.Record),
                ["AuthorKey"] = authoredHere ? new BsonValue(CheckpointKey(operation.AgreementId, id.OriginId)) : BsonValue.Null,
                ["RecordId"] = operation.Record.RecordId, ["Kind"] = (int)operation.Record.Kind,
                ["Parents"] = new BsonArray(operation.Parents.Select(parent => (BsonValue)new BsonDocument
                    { ["OriginInstanceId"] = parent.OriginId, ["OperationId"] = parent.OperationId })),
                ["Tombstone"] = operation.Tombstone, ["PayloadDigest"] = operation.PayloadDigest, ["Payload"] = operation.Payload.ToArray()
            });
        }

        /// <summary>Stores the remote version, original receipt, and receive cursor within the caller's transaction.</summary>
        public void CommitReceive(DirectPeerBaselineManifest manifest, DirectPeerRecordOperation operation, DirectPeerRecordReceipt receipt)
        {
            Check();
            AddOperation(operation, authoredHere: false);
            AddReceipt(receipt);
            UpdateCursor(manifest, receipt.Version.OriginId, "ThroughSequence", receipt.Sequence);
        }

        private void AddReceipt(DirectPeerRecordReceipt receipt)
        {
            Check();
            database.GetCollection<BsonDocument>(DirectReceipts).Insert(new BsonDocument
            {
                ["_id"] = VersionKey(receipt.AgreementId, receipt.Version), ["AgreementId"] = receipt.AgreementId,
                ["SnapshotId"] = receipt.SnapshotId, ["LibraryId"] = receipt.LibraryId,
                ["OriginInstanceId"] = receipt.Version.OriginId, ["OperationId"] = receipt.Version.OperationId,
                ["RecordId"] = receipt.Record.RecordId, ["Kind"] = (int)receipt.Record.Kind, ["Sequence"] = receipt.Sequence,
                ["PayloadDigest"] = receipt.PayloadDigest, ["Effect"] = receipt.ConflictId is null ? "Applied" : "ConflictStored",
                ["Result"] = receipt.ConflictId is null ? BsonValue.Null : new BsonValue(receipt.ConflictId)
            });
        }

        /// <inheritdoc />
        public void AdvanceAcknowledgment(DirectPeerBaselineManifest manifest, Guid origin, long through) =>
            UpdateCursor(manifest, origin, "PeerAcknowledgedThrough", through);

        private void UpdateCursor(DirectPeerBaselineManifest manifest, Guid origin, string member, long through)
        {
            Check();
            var table = database.GetCollection<BsonDocument>(BaselineCursors);
            var row = table.FindById(CheckpointKey(manifest.AgreementId, origin)) ?? throw InvalidRecord();
            if (ReadPeerId(row["ActiveSnapshotId"]) != manifest.SnapshotId || !row[member].IsInt64 || row[member].AsInt64 >= through)
                throw InvalidRecord();
            row[member] = through;
            if (!table.Update(row))
                throw InvalidRecord();
        }

        private ILiteCollection<BsonDocument> ChangeTable() => database.GetCollection<BsonDocument>(DirectChanges);

        private static DirectPeerRecordOperation ReadOperation(BsonDocument row)
        {
            if (!row["Parents"].IsArray || !row["Payload"].IsBinary || !row["Tombstone"].IsBoolean || !row["Sequence"].IsInt64)
                throw InvalidRecord();
            var id = new DirectPeerVersionId(ReadPeerId(row["OriginInstanceId"]), ReadPeerId(row["OperationId"]));
            var record = ReadRecordKey(row);
            var parents = row["Parents"].AsArray.Select(ReadPeerDocument).Select(value => new DirectPeerVersionId(
                ReadPeerId(value["OriginInstanceId"]), ReadPeerId(value["OperationId"])));
            return new(ReadPeerId(row["AgreementId"]), ReadPeerId(row["LibraryId"]), ReadPeerId(row["SnapshotId"]), ReadPeerId(row["RootOperationId"]),
                id, row["Sequence"].AsInt64, record, [.. parents], row["Tombstone"].AsBoolean, [.. row["Payload"].AsBinary], row["PayloadDigest"].AsString);
        }

        private static DirectPeerRecordKey ReadRecordKey(BsonDocument row) => new((CatalogEntityKind)row["Kind"].AsInt32, ReadPeerId(row["RecordId"]));
        private static string VersionKey(Guid agreement, DirectPeerVersionId version) => $"{agreement:N}:{version.OriginId:N}:{version.OperationId:N}";
        private static string ChangeKey(Guid agreement, Guid origin, long sequence) => string.Create(CultureInfo.InvariantCulture, $"{agreement:N}:{origin:N}:{sequence:D20}");
        private static string RecordKey(Guid agreement, Guid snapshot, DirectPeerRecordKey record) =>
            string.Create(CultureInfo.InvariantCulture, $"{agreement:N}:{snapshot:N}:{(int)record.Kind}:{record.RecordId:N}");
        private static InvalidDataException InvalidRecord() => new("Stored direct peer record state is inconsistent.");
    }
}
