using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Persists staged baseline rows, active catalog bindings, and the paired origin checkpoints.</summary>
/// <remarks>2026-11-29: Bind FR-PEERSYNC-001#ac-library-baseline and TR-PEERSYNC-ARCH-001#ac-scoped-effects to the desktop write lane.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <inheritdoc />
    Task<Outcome<TResult>> IWriteUnitOfWork<IDirectPeerBaselineRepository>.ExecuteAsync<TResult>(
        Func<IDirectPeerBaselineRepository, Outcome<TResult>> write, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(write);
        return OnLaneAsync(() => TransactPeerAgreement(write, token), token);
    }

    private sealed partial class DirectPeerAgreements
    {
        private const string BaselineSnapshots = "direct_peer_snapshots";
        private const string BaselineRows = "direct_peer_snapshot_rows";
        private const string BaselineCursors = "direct_peer_checkpoints";

        /// <inheritdoc />
        public DirectPeerBaselineJob? FindBaselineAdmission(Guid instanceId, Guid operationId)
        {
            Check();
            var admission = admissions.FindById(AdmissionKey(instanceId, operationId));
            if (admission is null)
                return null;
            var id = ReadPeerId(admission["ProposalId"]);
            var job = ReadBaseline(id)?.Job;
            if (job is null || job.JobId != operationId || !admission["RequestKind"].IsString ||
                !string.Equals(admission["RequestKind"].AsString, nameof(StartDirectPeerSync), StringComparison.Ordinal) ||
                ReadPeerId(ReadPeerDocument(admission["Result"])["JobId"]) != job.JobId ||
                !admission["IntentDigest"].IsString || !string.Equals(admission["IntentDigest"].AsString, IntentDigest(job.Request), StringComparison.Ordinal))
                throw InvalidBaseline();
            return job;
        }

        /// <inheritdoc />
        public void AddBaselineJob(Guid instanceId, DirectPeerBaselineJob job)
        {
            Check();
            var selection = job.Request;
            var agreement = AgreementRow(selection.AgreementId);
            agreement["LocalJob"] = new BsonDocument { ["JobId"] = job.JobId, ["ExpectedAgreementRevision"] = selection.ExpectedAgreementRevision,
                ["LocalCatalogId"] = selection.LocalCatalogId, ["CatalogChoice"] = (int)selection.CatalogChoice,
                ["ReceivingRootId"] = selection.ReceivingRootId is { } root ? new BsonValue(root) : BsonValue.Null };
            UpdateAgreement(agreement);
            admissions.Insert(new BsonDocument
            {
                ["_id"] = AdmissionKey(instanceId, job.JobId), ["RequestKind"] = nameof(StartDirectPeerSync),
                ["IntentDigest"] = IntentDigest(selection), ["ProposalId"] = selection.AgreementId,
                ["Result"] = new BsonDocument { ["JobId"] = job.JobId }
            });
        }

        /// <inheritdoc />
        public bool CatalogAvailable(Guid agreementId, Guid configuredCatalogId, StartDirectPeerSync selection)
        {
            Check();
            var catalog = selection.LocalCatalogId;
            if (selection.CatalogChoice == DirectPeerCatalogChoice.UseSourceCatalog)
                return catalog == configuredCatalogId;
            if ((selection.CatalogChoice == DirectPeerCatalogChoice.UseEmptyCatalog) != (catalog == configuredCatalogId))
                return false;
            if (agreements.FindAll().Any(row => ReadPeerId(row["_id"]) != agreementId &&
                (row["LocalCatalogId"].IsGuid || string.Equals(row["State"].AsString, "Active", StringComparison.Ordinal)) &&
                row["LocalJob"].IsDocument && ReadPeerDocument(row["LocalJob"])["LocalCatalogId"].AsGuid == catalog &&
                ReadPeerDocument(row["LocalJob"])["CatalogChoice"].AsInt32 != (int)DirectPeerCatalogChoice.UseSourceCatalog))
                return false;
            return !new[] { "catalog_artists", "catalog_albums", "catalog_tracks", "catalog_playlists", "listening_records", "shared_preference_cache" }
                .Any(name => database.GetCollection<BsonDocument>(name).Exists(Query.EQ("LibraryId", catalog)));
        }

        /// <inheritdoc />
        public DirectPeerBaselineProgress? ReadBaseline(Guid agreementId)
        {
            Check();
            var agreement = agreements.FindById(agreementId);
            if (agreement is null || agreement["LocalJob"].IsNull)
                return null;
            var job = ReadJob(agreementId, ReadPeerDocument(agreement["LocalJob"]));
            if (agreement["PendingSnapshotId"].IsNull)
            {
                if (!agreement["ActiveSnapshotId"].IsNull || !agreement["LocalCatalogId"].IsNull)
                    throw InvalidBaseline();
                return new(job, null, 0, DirectPeerSyncStage.Admitted, null, []);
            }
            var snapshot = ReadPeerId(agreement["PendingSnapshotId"]);
            var saved = database.GetCollection<BsonDocument>(BaselineSnapshots).FindById(SnapshotKey(agreementId, snapshot)) ?? throw InvalidBaseline();
            var manifest = new DirectPeerBaselineManifest(ReadPeerId(saved["AgreementId"]), ReadPeerId(saved["LibraryId"]), snapshot,
                ReadPeerId(saved["SourceInstanceId"]), ReadPeerId(saved["TargetInstanceId"]), saved["SourceThroughSequence"].AsInt64,
                saved["RowCount"].AsInt32, saved["ManifestDigest"].AsString);
            var received = saved["NextOffset"].AsInt32;
            if (manifest.AgreementId != agreementId || ReadPeerId(agreement["LibraryId"]) != manifest.LibraryId ||
                ReadPeerId(saved["SnapshotId"]) != snapshot || !DirectPeerBaselineProtocol.IsValid(manifest) || received < 0 || received > manifest.RowCount)
                throw InvalidBaseline();
            var stage = saved["State"].AsString switch
            {
                "Staging" when received < manifest.RowCount => DirectPeerSyncStage.StagingBaseline,
                "Verified" when received == manifest.RowCount => DirectPeerSyncStage.VerifiedBaseline,
                "Activated" when received == manifest.RowCount => DirectPeerSyncStage.Incremental,
                _ => throw InvalidBaseline()
            };
            if (stage != DirectPeerSyncStage.Incremental)
            {
                if (!agreement["ActiveSnapshotId"].IsNull || !agreement["LocalCatalogId"].IsNull)
                    throw InvalidBaseline();
                return new(job, manifest, received, stage, null, []);
            }
            var catalog = ReadPeerId(agreement["LocalCatalogId"]);
            if (ReadPeerId(agreement["ActiveSnapshotId"]) != snapshot || catalog != job.Request.LocalCatalogId)
                throw InvalidBaseline();
            if (!agreement["BaselinePeerConfirmed"].IsNull && !agreement["BaselinePeerConfirmed"].IsBoolean)
                throw InvalidBaseline();
            return new(job, manifest, received, stage, catalog, [ReadCheckpoint(manifest, manifest.SourceId), ReadCheckpoint(manifest, manifest.TargetId)])
                { PeerConfirmed = agreement["BaselinePeerConfirmed"].IsBoolean && agreement["BaselinePeerConfirmed"].AsBoolean };
        }

        /// <inheritdoc />
        public void ConfirmBaselinePeer(Guid agreementId)
        {
            Check();
            var agreement = AgreementRow(agreementId);
            agreement["BaselinePeerConfirmed"] = true;
            UpdateAgreement(agreement);
        }

        /// <inheritdoc />
        public void SaveBaseline(DirectPeerBaselineManifest manifest, int received, DirectPeerSyncStage stage)
        {
            Check();
            var agreement = AgreementRow(manifest.AgreementId);
            agreement["PendingSnapshotId"] = manifest.SnapshotId;
            UpdateAgreement(agreement);
            database.GetCollection<BsonDocument>(BaselineSnapshots).Upsert(new BsonDocument
            {
                ["_id"] = SnapshotKey(manifest.AgreementId, manifest.SnapshotId), ["AgreementId"] = manifest.AgreementId,
                ["SnapshotId"] = manifest.SnapshotId, ["LibraryId"] = manifest.LibraryId, ["SourceInstanceId"] = manifest.SourceId,
                ["TargetInstanceId"] = manifest.TargetId, ["ManifestDigest"] = manifest.Digest, ["SourceThroughSequence"] = manifest.SourceThroughSequence,
                ["NextOffset"] = received, ["RowCount"] = manifest.RowCount,
                ["State"] = stage == DirectPeerSyncStage.VerifiedBaseline ? "Verified" : "Staging"
            });
        }

        /// <inheritdoc />
        public DirectPeerBaselineRow? FindBaselineRow(DirectPeerBaselineManifest manifest, int offset, DirectPeerRecordKinds allowed)
        {
            Check();
            var row = database.GetCollection<BsonDocument>(BaselineRows).FindById(RowKey(manifest, offset));
            if (row is null)
                return null;
            if (!row["Payload"].IsBinary || ReadPeerId(row["AgreementId"]) != manifest.AgreementId ||
                ReadPeerId(row["SnapshotId"]) != manifest.SnapshotId || row["Offset"].AsInt32 != offset)
                throw InvalidBaseline();
            ImmutableArray<byte> payload = [.. row["Payload"].AsBinary];
            var record = DirectPeerBaselineProtocol.Decode(manifest, allowed, payload);
            if (record is null || (int)record.Change.Kind != row["Kind"].AsInt32 || record.Change.RecordId != ReadPeerId(row["RecordId"]) ||
                record.SourceRevision != row["RecordVersion"].AsInt64)
                throw InvalidBaseline();
            return new(record, payload);
        }

        /// <inheritdoc />
        public void InsertBaselineRow(DirectPeerBaselineManifest manifest, int offset, DirectPeerBaselineRow row)
        {
            Check();
            database.GetCollection<BsonDocument>(BaselineRows).Insert(new BsonDocument
            {
                ["_id"] = RowKey(manifest, offset), ["AgreementId"] = manifest.AgreementId, ["SnapshotId"] = manifest.SnapshotId, ["Offset"] = offset,
                ["Kind"] = (int)row.Record.Change.Kind, ["RecordId"] = row.Record.Change.RecordId, ["RecordVersion"] = row.Record.SourceRevision,
                ["Payload"] = row.Payload.ToArray()
            });
        }

        /// <inheritdoc />
        public void ActivateBaseline(DirectPeerBaselineJob job, DirectPeerBaselineManifest manifest)
        {
            Check();
            var agreement = AgreementRow(manifest.AgreementId);
            var snapshots = database.GetCollection<BsonDocument>(BaselineSnapshots);
            var snapshot = snapshots.FindById(SnapshotKey(manifest.AgreementId, manifest.SnapshotId)) ?? throw InvalidBaseline();
            agreement["LocalCatalogId"] = job.Request.LocalCatalogId;
            agreement["ActiveSnapshotId"] = manifest.SnapshotId;
            snapshot["State"] = "Activated";
            UpdateAgreement(agreement);
            if (!snapshots.Update(snapshot))
                throw InvalidBaseline();
            InsertCheckpoint(manifest, manifest.SourceId, manifest.SourceThroughSequence);
            InsertCheckpoint(manifest, manifest.TargetId, 0);
        }

        private void InsertCheckpoint(DirectPeerBaselineManifest manifest, Guid origin, long through) =>
            database.GetCollection<BsonDocument>(BaselineCursors).Insert(new BsonDocument
            {
                ["_id"] = CheckpointKey(manifest.AgreementId, origin), ["AgreementId"] = manifest.AgreementId,
                ["OriginInstanceId"] = origin, ["LibraryId"] = manifest.LibraryId, ["ActiveSnapshotId"] = manifest.SnapshotId,
                ["ThroughSequence"] = through, ["PeerAcknowledgedThrough"] = 0L
            });

        private DirectPeerCheckpoint ReadCheckpoint(DirectPeerBaselineManifest manifest, Guid origin)
        {
            var row = database.GetCollection<BsonDocument>(BaselineCursors).FindById(CheckpointKey(manifest.AgreementId, origin)) ?? throw InvalidBaseline();
            if (ReadPeerId(row["AgreementId"]) != manifest.AgreementId || ReadPeerId(row["OriginInstanceId"]) != origin ||
                ReadPeerId(row["LibraryId"]) != manifest.LibraryId || ReadPeerId(row["ActiveSnapshotId"]) != manifest.SnapshotId ||
                !row["ThroughSequence"].IsInt64 || row["ThroughSequence"].AsInt64 < (origin == manifest.SourceId ? manifest.SourceThroughSequence : 0) ||
                !row["PeerAcknowledgedThrough"].IsInt64 || row["PeerAcknowledgedThrough"].AsInt64 < 0)
                throw InvalidBaseline();
            return new(origin, row["ThroughSequence"].AsInt64, row["PeerAcknowledgedThrough"].AsInt64);
        }

        private static DirectPeerBaselineJob ReadJob(Guid agreementId, BsonDocument row)
        {
            var kind = (DirectPeerCatalogChoice)row["CatalogChoice"].AsInt32;
            var id = ReadPeerId(row["JobId"]);
            var catalog = ReadPeerId(row["LocalCatalogId"]);
            var revision = row["ExpectedAgreementRevision"].AsInt64;
            var root = row["ReceivingRootId"].IsNull ? (Guid?)null : ReadPeerId(row["ReceivingRootId"]);
            if (!Enum.IsDefined(kind) || id == Guid.Empty || catalog == Guid.Empty || revision <= 0 || root == Guid.Empty)
                throw InvalidBaseline();
            return new(id, new(agreementId, revision, catalog, kind, root));
        }

        private BsonDocument AgreementRow(Guid agreementId) => agreements.FindById(agreementId) ?? throw InvalidBaseline();

        private void UpdateAgreement(BsonDocument row)
        {
            if (!agreements.Update(row))
                throw InvalidBaseline();
        }

        private static string IntentDigest(StartDirectPeerSync selection) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(selection)));
        private static string SnapshotKey(Guid agreement, Guid snapshot) => $"{agreement:N}:{snapshot:N}";
        private static string RowKey(DirectPeerBaselineManifest manifest, int offset) => string.Create(CultureInfo.InvariantCulture,
            $"{SnapshotKey(manifest.AgreementId, manifest.SnapshotId)}:{offset}");
        private static string CheckpointKey(Guid agreement, Guid origin) => $"{agreement:N}:{origin:N}";
        private static InvalidDataException InvalidBaseline() => new("Stored direct peer baseline state is invalid.");
    }
}
