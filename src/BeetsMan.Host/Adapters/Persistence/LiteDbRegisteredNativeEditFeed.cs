using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore
{
    private const string RegisteredNativeEditBaselineType = "RegisteredNativeEditBaseline";
    private const string RegisteredNativeEditFeedKind = "NativeMetadataEdit";

    /// <inheritdoc />
    Task<HostOutcome<RegisteredNativeEditPage>> IHostRegisteredNativeEditStore.ReadNativeEditAsync(ReadRegisteredNativeEdit query,
        AuthenticatedHostInstance caller, CancellationToken token) => ExecuteAsync<RegisteredNativeEditPage>(_ =>
    {
        if (query is null || query.AfterPosition < 0)
            return new HostOutcome<RegisteredNativeEditPage>.Rejected("registered-native-edit-cursor-invalid");
        var validated = CheckRegisteredNativeEditAccess(query.Access, caller);
        if (validated is not HostOutcome<bool>.Success)
            return validated.PropagateFailure<RegisteredNativeEditPage>();

        var library = query.Access.Enrollment.LibraryId;
        var head = ReadFeedHead(database, library);
        var after = query.AfterPosition;
        var upper = head["CurrentRevision"].AsInt64;
        if (after < query.Access.StartingCheckpoint || after > upper || after < head["MinRetainedRevision"].AsInt64)
            return new HostOutcome<RegisteredNativeEditPage>.Rejected("registered-native-edit-cursor-invalid", upper, Conflict: true);

        var page = new RegisteredNativeEditPage(library, query.Access.Enrollment.AgreementId, query.Access.SnapshotId, caller.InstanceId,
            after, after, upper);
        if (after == upper)
            return new HostOutcome<RegisteredNativeEditPage>.Success(page);
        var next = after + 1;
        var row = database.GetCollection<BsonDocument>("revision_changes").FindById(FeedId(library, next));
        if (row is null || !row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != library || !row["Revision"].IsInt64 ||
            row["Revision"].AsInt64 != next || !row["Changes"].IsArray)
            return new HostOutcome<RegisteredNativeEditPage>.Unavailable("registered-native-edit-feed-position-unavailable");

        if (row["Changes"].AsArray.Any(change => change.IsDocument && Text(change.AsDocument, "Kind") == RegisteredNativeEditFeedKind))
        {
            var publication = ReadRegisteredNativeEditPublication(row, library, next);
            return publication is null ? new HostOutcome<RegisteredNativeEditPage>.Unavailable("registered-native-edit-publication-invalid") :
                new HostOutcome<RegisteredNativeEditPage>.Success(page with { ThroughPosition = next, Native = publication });
        }
        if (row["Changes"].AsArray.Any(change => change.IsDocument && Text(change.AsDocument, "Kind") == RegisteredMetadataSettlementFeedKind))
        {
            var publication = ReadRegisteredMetadataSettlementFeed(row, library, next);
            return publication is null ? new HostOutcome<RegisteredNativeEditPage>.Unavailable("registered-native-metadata-settlement-publication-invalid") :
                new HostOutcome<RegisteredNativeEditPage>.Success(page with { ThroughPosition = next, MetadataSettlement = publication });
        }
        if (row["Changes"].AsArray.Any(change => change.IsDocument && Text(change.AsDocument, "Kind") == RegisteredNativeRatingFeedKind))
        {
            var publication = ReadRegisteredRatingFeed(row, library, next);
            return publication is null ? new HostOutcome<RegisteredNativeEditPage>.Unavailable("registered-native-rating-publication-invalid") :
                new HostOutcome<RegisteredNativeEditPage>.Success(page with { ThroughPosition = next, Rating = publication });
        }
        if (row["Changes"].AsArray.Any(change => change.IsDocument && Text(change.AsDocument, "Kind") == RegisteredRatingResolutionFeedKind))
        {
            var publication = ReadRegisteredRatingResolutionFeed(row, library, next);
            return publication is null ? new HostOutcome<RegisteredNativeEditPage>.Unavailable("registered-native-rating-resolution-publication-invalid") :
                new HostOutcome<RegisteredNativeEditPage>.Success(page with { ThroughPosition = next, RatingResolution = publication });
        }
        if (row["Changes"].AsArray.Any(change => change.IsDocument && Text(change.AsDocument, "Kind") == RegisteredListenerFeedKind))
        {
            var publication = ReadRegisteredNativeListenerFeed(row, library, next);
            return publication is null ? new HostOutcome<RegisteredNativeEditPage>.Unavailable("registered-native-listener-publication-invalid") :
                new HostOutcome<RegisteredNativeEditPage>.Success(page with { ThroughPosition = next, Listener = publication });
        }
        if (!row[RegisteredPlaylistRecipientFeedProof].IsNull)
        {
            var publication = ReadRegisteredPlaylistRecipientFeed(row, library, next);
            return publication is null ? new HostOutcome<RegisteredNativeEditPage>.Unavailable("registered-native-playlist-recipient-publication-invalid") :
                new HostOutcome<RegisteredNativeEditPage>.Success(page with { ThroughPosition = next, PlaylistRecipientSettlement = publication });
        }
        if (!row["NativePlaylistPublication"].IsNull)
        {
            var publication = ReadRegisteredPlaylistFeed(row, library, next);
            return publication is null ? new HostOutcome<RegisteredNativeEditPage>.Unavailable("registered-native-playlist-publication-invalid") :
                new HostOutcome<RegisteredNativeEditPage>.Success(page with { ThroughPosition = next, Playlist = publication });
        }

        var ordinary = ReadReplicaRevision(row, library, next);
        return ordinary is not null && CatalogFeedProtocol.IsValid(new CatalogFeedPage(library, caller.InstanceId, after, next, upper, [ordinary]))
            ? new HostOutcome<RegisteredNativeEditPage>.Success(page with { ThroughPosition = next, Ordinary = ordinary })
            : new HostOutcome<RegisteredNativeEditPage>.Unavailable("registered-native-edit-feed-position-unavailable");
    }, token);

    /// <summary>Rechecks actual current enrollment, exact pinned manifest and the unchanged Desktop's durable baseline claim.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and ac-mutual-enrollment fence both directions to one verified baseline.</remarks>
    private HostOutcome<bool> CheckRegisteredNativeEditAccess(RegisteredNativeEditAccess access, AuthenticatedHostInstance caller,
        bool allowNewClaim = true)
    {
        if (access is not { Enrollment: { } enrollment, StartingCheckpoint: >= 0 } || enrollment.LibraryId != caller.LibraryId ||
            access.SnapshotId == Guid.Empty || access.LocalCatalogId == Guid.Empty ||
            !NativeReplicaEnrollmentProtocol.IsScopeDigest(access.ManifestDigest) || !NativeReplicaEnrollmentProtocol.IsScopeDigest(access.LocalApprovalDigest))
            return new HostOutcome<bool>.Rejected("registered-native-edit-baseline-invalid");

        var loaded = ReadNativeBaselinePin(enrollment, access.SnapshotId, caller);
        if (loaded is not HostOutcome<HostNativeBaselinePin?>.Success { Value: var pin })
            return loaded.PropagateFailure<bool>();
        if (pin is null || pin.RecipientInstanceId != caller.InstanceId || pin.StartingCheckpoint != access.StartingCheckpoint ||
            !string.Equals(pin.Digest, access.ManifestDigest, StringComparison.Ordinal))
            return new HostOutcome<bool>.Rejected("registered-native-edit-baseline-mismatch", Conflict: true);

        var claim = FormattableString.Invariant(
            $"registered-native-edit-baseline-v1/{enrollment.LibraryId:N}/{enrollment.AgreementId:N}/{access.SnapshotId:N}");
        var operation = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(claim)).AsSpan(0, 16));
        var id = OperationId(new HostOperationKey(caller.InstanceId, operation));
        var receipts = database.GetCollection<BsonDocument>("operation_receipts");
        var row = receipts.FindById(id);
        if (row is not null)
        {
            if (!row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != enrollment.LibraryId || !row["AgreementId"].IsGuid ||
                row["AgreementId"].AsGuid != enrollment.AgreementId || !row["OriginInstanceId"].IsGuid ||
                row["OriginInstanceId"].AsGuid != caller.InstanceId || !row["OperationId"].IsGuid || row["OperationId"].AsGuid != operation ||
                !row["Receipt"].IsDocument || Text(row, "IntentFingerprint") != access.LocalApprovalDigest)
                return new HostOutcome<bool>.Rejected("registered-native-edit-baseline-claim-changed", Conflict: true);
            var proof = row["Receipt"].AsDocument;
            return Text(proof, "Type") == RegisteredNativeEditBaselineType && proof["Version"].IsInt32 && proof["Version"].AsInt32 == 1 &&
                proof["LocalCatalogId"].IsGuid && proof["LocalCatalogId"].AsGuid == access.LocalCatalogId &&
                proof["SnapshotId"].IsGuid && proof["SnapshotId"].AsGuid == access.SnapshotId && proof["StartingCheckpoint"].IsInt64 &&
                proof["StartingCheckpoint"].AsInt64 == access.StartingCheckpoint && Text(proof, "ManifestDigest") == access.ManifestDigest
                ? new HostOutcome<bool>.Success(true) : new HostOutcome<bool>.Rejected("registered-native-edit-baseline-claim-changed", Conflict: true);
        }

        if (!allowNewClaim)
            return new HostOutcome<bool>.Rejected("registered-native-edit-baseline-claim-unavailable", Conflict: true);
        receipts.Insert(new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = enrollment.LibraryId, ["AgreementId"] = enrollment.AgreementId,
            ["OriginInstanceId"] = caller.InstanceId, ["OperationId"] = operation, ["IntentFingerprint"] = access.LocalApprovalDigest,
            ["Receipt"] = new BsonDocument
            {
                ["Type"] = RegisteredNativeEditBaselineType, ["Version"] = 1, ["LocalCatalogId"] = access.LocalCatalogId,
                ["SnapshotId"] = access.SnapshotId, ["StartingCheckpoint"] = access.StartingCheckpoint, ["ManifestDigest"] = access.ManifestDigest
            }
        });
        return new HostOutcome<bool>.Success(true);
    }

    /// <summary>Commits the original acknowledgement and the complete verified native publication together on the Host transaction.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories maintains one ordered checkpoint with the existing registered catalog feed.</remarks>
    private bool WriteRegisteredNativeEditPublication(BsonDocument head, SubmitRegisteredNativeEdit submission, NativeApprovedOperation approval,
        NativeMutationReadback mutation, RegisteredNativeEditReceipt receipt)
    {
        var original = new HostOperationKey(receipt.OriginInstanceId, receipt.OperationId);
        var table = database.GetCollection<BsonDocument>("operation_receipts");
        var row = table.FindById(OperationId(original));
        if (row is null || !row["Receipt"].IsDocument || Text(row["Receipt"].AsDocument, "Type") != NativeApplyReceiptType)
            return false;
        row["Receipt"].AsDocument["RegisteredNativeEditReceipt"] = JsonSerializer.Serialize(receipt, RegisteredNativeEditJson.Default.RegisteredNativeEditReceipt);
        if (!table.Update(row))
            return false;
        var publication = new RegisteredNativeEditPublication(receipt, submission.Edit, approval, mutation);
        AppendFeed(database, head, receipt.HostPosition, original, new BsonArray(FeedUpsert(RegisteredNativeEditFeedKind,
            new BsonDocument { ["LibraryId"] = receipt.LibraryId, ["Publication"] = JsonSerializer.Serialize(publication, RegisteredNativeEditJson.Default.RegisteredNativeEditPublication) })),
            recipient => HasRegisteredNativeNotificationBaseline(receipt.LibraryId, recipient));
        return true;
    }

    /// <summary>Includes notifications only for active recipients with their own retained exact native baseline approval.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and TR-RECORDS-ARCH-001#ac-litedb-repositories fence the complete native delivery set.</remarks>
    private bool HasRegisteredNativeNotificationBaseline(Guid library, Guid recipient)
    {
        var caller = new AuthenticatedHostInstance(library, recipient);
        return database.GetCollection<BsonDocument>("operation_receipts")
            .Find(Query.And(Query.EQ("LibraryId", library), Query.EQ("OriginInstanceId", recipient))).Any(row =>
            {
                if (!row["AgreementId"].IsGuid || !row["OperationId"].IsGuid || !row["Receipt"].IsDocument ||
                    Text(row["Receipt"].AsDocument, "Type") != RegisteredNativeBaselineReceipt)
                    return false;
                var receipt = row["Receipt"].AsDocument;
                return receipt["AgreementRevision"].IsInt64 && Text(receipt, "ScopeDigest") is { } digest &&
                    ReadNativeBaselinePin(new(library, row["AgreementId"].AsGuid, receipt["AgreementRevision"].AsInt64, digest),
                        row["OperationId"].AsGuid, caller) is HostOutcome<HostNativeBaselinePin?>.Success { Value: not null };
            });
    }

    /// <summary>Reopens the exact original response only when it agrees with the journal and immutable author submission.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation returns the original position and revision across a lost response.</remarks>
    private static RegisteredNativeEditReceipt? ReadRegisteredNativeEditReceipt(BsonDocument? row, SubmitRegisteredNativeEdit submission, NativeApplyRecord applied)
    {
        if (row is null || !row["Receipt"].IsDocument || applied.Checkpoint is not { Route: NativeApplyRoute.HostPublication } checkpoint ||
            Text(row["Receipt"].AsDocument, "Type") != NativeApplyReceiptType ||
            Text(row["Receipt"].AsDocument, "RegisteredNativeEditReceipt") is not { } json ||
            Text(row, "IntentFingerprint") != applied.Approval.ApprovedIntentDigest)
            return null;
        var key = applied.Approval.Intent.Key;
        var receipt = ReadRegisteredNativeEditJson(json, RegisteredNativeEditJson.Default.RegisteredNativeEditReceipt);
        return receipt == new RegisteredNativeEditReceipt(key.LibraryId, key.AgreementId, key.OriginInstanceId, key.OperationId, submission.Edit.Position,
            checkpoint.Position, (applied.Approval.Intent.ExpectedNativeRevision ?? 0) + 1, submission.Edit.Approval.ApprovedIntentDigest) ? receipt : null;
    }

    /// <summary>Checks the exact owning publication, operation attribution and envelope on an authorized feed read.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation refuses malformed or mixed native feed rows rather than skipping progress.</remarks>
    private static RegisteredNativeEditPublication? ReadRegisteredNativeEditPublication(BsonDocument row, Guid library, long revision)
    {
        if (row["Changes"].AsArray.Count != 1 || !row["Changes"].AsArray[0].IsDocument)
            return null;
        var entry = row["Changes"].AsArray[0].AsDocument;
        if (!entry["Version"].IsInt32 || entry["Version"].AsInt32 != 1 || Text(entry, "Kind") != RegisteredNativeEditFeedKind ||
            Text(entry, "Operation") != "Upsert" || !entry["Payload"].IsDocument)
            return null;
        var payload = entry["Payload"].AsDocument;
        if (!payload["LibraryId"].IsGuid || payload["LibraryId"].AsGuid != library || Text(payload, "Publication") is not { } json)
            return null;
        var publication = ReadRegisteredNativeEditJson(json, RegisteredNativeEditJson.Default.RegisteredNativeEditPublication);
        if (publication is not { Receipt: { } receipt, Author: { Approval: { Intent.Key: { } original } authorApproval, Readback: { } originalReadback } author,
                HostApproval: { Intent.Key: { } key } approval, HostReadback: { } readback } || !row["OriginInstanceId"].IsGuid ||
            !row["OperationId"].IsGuid || receipt.LibraryId != library || receipt.HostPosition != revision ||
            receipt.OriginInstanceId != row["OriginInstanceId"].AsGuid || receipt.OperationId != row["OperationId"].AsGuid ||
            receipt.AuthorPosition != author.Position || receipt.OriginalApprovalDigest != author.Approval.ApprovedIntentDigest ||
            key != new NativeReplicaOperationKey(library, receipt.AgreementId, receipt.OriginInstanceId, receipt.OperationId) ||
            original.LibraryId != library || original.OriginInstanceId != key.OriginInstanceId || original.OperationId != key.OperationId ||
            !RegisteredNativePathTransfer.MatchesDestination(authorApproval, approval.Intent) ||
            !NativeApplyJournalStorage.ValidApproval(approval) || !NativeApplyJournalStorage.ValidApproval(authorApproval) ||
            !NativeMetadataReplicaValues.SameEditableValues(authorApproval.Intent.Before, approval.Intent.Before) ||
            !NativeMetadataReplicaValues.SameEditableValues(originalReadback.Record, readback.Record) ||
            NativeApplyJournalStorage.NativeEffectFailure(authorApproval, new(original, authorApproval.ApprovedIntentDigest, originalReadback)) is not null ||
            NativeApplyJournalStorage.NativeEffectFailure(approval, new(key, approval.ApprovedIntentDigest, readback)) is not null)
            return null;
        return publication;
    }

    private static T? ReadRegisteredNativeEditJson<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) where T : class
    {
        try { return JsonSerializer.Deserialize(json, info); }
        catch (JsonException) { return null; }
    }
}
