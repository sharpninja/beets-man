using BeetsMan.Desktop.Application.PeerSync;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Queries changing catalog keys and adds exact local resolution receipts to the existing journal.</summary>
/// <remarks>2026-11-29: Derive open conflicts from durable versions and avoid a separate conflict cache for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore
{
    private sealed partial class DirectPeerAgreements
    {
        /// <inheritdoc />
        public IReadOnlyDictionary<DirectPeerRecordKey, int> ListBaselineOffsets(DirectPeerBaselineManifest manifest)
        {
            Check();
            var rows = database.GetCollection<BsonDocument>(BaselineRows).Find(SnapshotScope(manifest));
            Dictionary<DirectPeerRecordKey, int> offsets = [];
            foreach (var row in rows)
            {
                if (!row["Offset"].IsInt32 || row["Offset"].AsInt32 < 0 || row["Offset"].AsInt32 >= manifest.RowCount ||
                    !offsets.TryAdd(ReadRecordKey(row), row["Offset"].AsInt32))
                    throw InvalidRecord();
            }
            return offsets.Count == manifest.RowCount ? offsets : throw InvalidRecord();
        }

        /// <inheritdoc />
        public IReadOnlyList<DirectPeerRecordKey> ListModifiedRecords(DirectPeerBaselineManifest manifest)
        {
            Check();
            return [.. ChangeTable().Find(SnapshotScope(manifest)).Select(ReadRecordKey).Distinct()];
        }

        /// <inheritdoc />
        public IReadOnlyList<DirectPeerRecordKey> ListConflictCandidates(DirectPeerBaselineManifest manifest)
        {
            Check();
            return [.. database.GetCollection<BsonDocument>(DirectReceipts).Find(Query.And(SnapshotScope(manifest), Query.EQ("Effect", "ConflictStored")))
                .Select(ReadRecordKey).Distinct()];
        }

        private static BsonExpression SnapshotScope(DirectPeerBaselineManifest manifest) => Query.And(Query.EQ("AgreementId", manifest.AgreementId),
            Query.EQ("SnapshotId", manifest.SnapshotId));

        /// <inheritdoc />
        public DirectPeerResolutionAdmission? FindResolution(Guid localInstanceId, Guid operationId)
        {
            Check();
            var row = admissions.FindById(AdmissionKey(localInstanceId, operationId));
            if (row is null)
                return null;
            var scope = ReadPeerId(row["ProposalId"]);
            var version = new DirectPeerVersionId(localInstanceId, ReadPeerId(ReadPeerDocument(row["Result"])["VersionOperationId"]));
            if (!row["RequestKind"].IsString || !string.Equals(row["RequestKind"].AsString, nameof(ResolveDirectPeerConflict), StringComparison.Ordinal) ||
                !row["IntentDigest"].IsString || row["IntentDigest"].AsString.Length != 64 || !row["IntentDigest"].AsString.All(char.IsAsciiHexDigit) ||
                FindOperation(scope, version) is not { } original || original.RootOperationId != operationId || original.Parents.Length < 2)
                throw InvalidRecord();
            return new(scope, row["IntentDigest"].AsString, new(operationId, version, null));
        }

        /// <inheritdoc />
        public void AddResolution(Guid localInstanceId, DirectPeerResolutionAdmission admission)
        {
            Check();
            admissions.Insert(new BsonDocument
            {
                ["_id"] = AdmissionKey(localInstanceId, admission.Receipt.OperationId), ["RequestKind"] = nameof(ResolveDirectPeerConflict),
                ["IntentDigest"] = admission.IntentDigest, ["ProposalId"] = admission.AgreementId,
                ["Result"] = new BsonDocument { ["VersionOperationId"] = admission.Receipt.Version.OperationId }
            });
        }
    }
}
