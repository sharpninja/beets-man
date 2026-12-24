using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Retains unavailable playlist membership with the independently verified originating baseline.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume keeps retired identities separate from stock native keys and live audio membership.</remarks>
    private static BsonDocument AttachRetiredPlaylistReferences(BsonDocument receipt, NativeReplicaBaselineManifest manifest, Guid catalog,
        string manifestDigest)
    {
        if (manifest.RetiredItemIds is not { } retired)
            return receipt;
        receipt["RetiredItemIds"] = new BsonArray(retired.Select(id => new BsonValue(id)));
        receipt["RetiredItemIdsDigest"] = RetiredPlaylistReferencesDigest(manifest.Scope.LibraryId, catalog, manifest.Scope.AgreementId,
            manifest.Scope.OperationId, manifest.RecipientInstanceId, manifestDigest, retired);
        return receipt;
    }

    /// <summary>Reads only retired Item references committed in a successful scoped Direct or Registered baseline receipt.</summary>
    private static HashSet<Guid> ReadInheritedRetiredPlaylistReferences(ILiteDatabase store, Guid library, Guid catalog)
    {
        var result = new HashSet<Guid>();
        foreach (var row in store.GetCollection<BsonDocument>("pending_operations").Find(Query.EQ("LibraryId", library)))
        {
            if (!RegisteredRevocationText(row, "State", "Accepted"))
                continue;
            BsonValue grant, scope, digest;
            BsonDocument receipt;
            if (RegisteredRevocationText(row, "CommandType", DirectNativeBaselineCommand) && row["NativeBaselineReceipt"].IsDocument &&
                NativeBaselineGuid(row["NativeBaselineReceipt"].AsDocument["LocalCatalogId"], catalog))
            {
                receipt = row["NativeBaselineReceipt"].AsDocument;
                grant = row["DirectAgreementId"];
                scope = receipt["ProfileId"];
                digest = receipt["SourceManifestDigest"];
            }
            else if (RegisteredRevocationText(row, "CommandType", RegisteredNativeBaselineCommand) && row["Payload"].IsDocument &&
                NativeBaselineGuid(row["Payload"].AsDocument["LocalCatalogId"], catalog) && row["BaselineReceipt"].IsDocument)
            {
                receipt = row["BaselineReceipt"].AsDocument;
                grant = row["AgreementId"];
                scope = row["Payload"].AsDocument["LocalCatalogId"];
                digest = receipt["ManifestDigest"];
            }
            else
                continue;

            if (receipt["RetiredItemIds"].IsNull && receipt["RetiredItemIdsDigest"].IsNull)
                continue;
            if (!receipt["RetiredItemIds"].IsArray || !receipt["RetiredItemIdsDigest"].IsString || !scope.IsGuid || scope.AsGuid == Guid.Empty ||
                !grant.IsGuid || grant.AsGuid == Guid.Empty || !row["OperationId"].IsGuid || row["OperationId"].AsGuid == Guid.Empty ||
                !row["OriginInstanceId"].IsGuid || row["OriginInstanceId"].AsGuid == Guid.Empty ||
                !digest.IsString || !IsNativeDigest(digest.AsString) ||
                !receipt["CatalogSha256"].IsString || !IsNativeDigest(receipt["CatalogSha256"].AsString))
                throw new IOException("The accepted retired playlist references are unreadable.");
            var local = row["OriginInstanceId"].AsGuid;
            var snapshot = row["OperationId"].AsGuid;
            var agreement = grant.AsGuid;
            var expectedId = OperationId(new(local, snapshot));
            if (RegisteredRevocationText(row, "CommandType", DirectNativeBaselineCommand))
                expectedId = $"direct/{agreement:N}/{expectedId}";
            var enrollment = store.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(NativeReplicaEnrollmentId(library, agreement));
            if (!RegisteredRevocationText(row, "_id", expectedId) || enrollment is null ||
                !NativeBaselineGuid(enrollment["LocalCatalogId"], catalog) || !receipt["StartingCheckpoint"].IsInt64 ||
                receipt["StartingCheckpoint"].AsInt64 < 0)
                throw new IOException("The accepted retired playlist scope is unavailable.");
            var values = receipt["RetiredItemIds"].AsArray;
            if (values.Any(value => !value.IsGuid))
                throw new IOException("The accepted retired playlist identifiers contain an invalid value.");
            var retired = values.Select(value => value.AsGuid).ToArray();
            if (!NativeReplicaBaselineProtocol.IsRetiredItemVector(retired) ||
                !RegisteredRevocationText(receipt, "RetiredItemIdsDigest",
                    RetiredPlaylistReferencesDigest(library, catalog, agreement, snapshot, local, digest.AsString, retired)))
                throw new IOException("The accepted retired playlist proof changed.");
            result.UnionWith(retired);
        }
        return result;
    }

    private static string RetiredPlaylistReferencesDigest(Guid library, Guid catalog, Guid agreement, Guid snapshot, Guid recipient,
        string manifest, Guid[] retired)
    {
        var scope = $"retired-playlist-refs-v1/{library:N}/{catalog:N}/{agreement:N}/{snapshot:N}/{recipient:N}/{manifest}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{scope}/{string.Join('/', retired.Select(item => item.ToString("N")))}")));
    }

    /// <summary>Finds exact applied native deletion evidence independently of any inherited baseline membership.</summary>
    private HashSet<Guid>? ReadDirectRetiredPlaylistReferences(NativeLibraryBinding binding, NativeWorkspaceRows live, CancellationToken token)
    {
        var retired = ReadInheritedRetiredPlaylistReferences(database, binding.LibraryId, binding.LocalCatalogId);
        retired.RemoveWhere(item => ReadDirectNativeEditMapping(binding, NativeEntityKind.Item, item) is not null);
        var library = binding.LibraryId;
        var journal = new NativeApplyJournalStorage(database);
        foreach (var row in database.GetCollection<BsonDocument>("native_apply_journal").Find(Query.EQ("LibraryId", library)))
        {
            token.ThrowIfCancellationRequested();
            if (!RegisteredRevocationText(row, "State", nameof(NativeApplyState.Applied)) || !row["AgreementId"].IsGuid ||
                !row["OriginInstanceId"].IsGuid || !row["OperationId"].IsGuid)
                continue;
            var key = new NativeReplicaOperationKey(library, row["AgreementId"].AsGuid, row["OriginInstanceId"].AsGuid, row["OperationId"].AsGuid);
            if (journal.Read(key) is { Failure: NativeJournalFailure.None, Value: { State: NativeApplyState.Applied,
                    Approval: { } approval, Verification: { Mutation: { } proof } } } &&
                IsCurrentlyRetiredForBaseline(binding, approval, proof))
                retired.Add(approval.Intent.StableEntityId);
        }

        foreach (var row in database.GetCollection<BsonDocument>(NativeEditOutboxCollection).Find(Query.EQ(OutboxLibrary, library)))
        {
            token.ThrowIfCancellationRequested();
            var edit = ReadNativeOutboxEntry(row);
            if (edit.Approval.Intent is not { Accepted: null } intent || intent.LocalCatalogId != binding.LocalCatalogId ||
                live.Tracks.ContainsKey(intent.StableEntityId))
                continue;
            // The native mutation can finish before the whole approved local review seals. Do not export that intermediate state.
            if (!RegisteredRevocationText(row["DeliveryState"].AsDocument, "State", "Deliverable"))
                return null;
            if (edit.Readback is { } proof && IsCurrentlyRetiredForBaseline(binding, edit.Approval, proof))
                retired.Add(intent.StableEntityId);
        }
        retired.ExceptWith(live.Tracks.Keys);
        retired.ExceptWith(live.Albums.Keys);
        return retired;
    }

    private bool IsCurrentlyRetiredForBaseline(NativeLibraryBinding binding, NativeApprovedOperation approval, NativeMutationReadback proof)
    {
        var intent = approval.Intent;
        return intent.Key.LibraryId == binding.LibraryId && intent.LocalCatalogId == binding.LocalCatalogId &&
            intent is { TargetKind: NativeEntityKind.Item, Before: { } before, Accepted: null } &&
            NativeMetadataReplicaValues.IsCatalogOnlyIntent(intent) &&
            NativeApplyJournalStorage.NativeEffectFailure(approval, new(intent.Key, approval.ApprovedIntentDigest, proof)) is null &&
            ReadDirectNativeEditMapping(binding, NativeEntityKind.Item, intent.StableEntityId) is { } mapped &&
            mapped.NativeKey == before.NativeKey && mapped.LastObservedRevision == intent.ExpectedNativeRevision + 1 &&
            string.Equals(mapped.NativeIdentityDigest, before.IdentityDigest, StringComparison.Ordinal);
    }
}
