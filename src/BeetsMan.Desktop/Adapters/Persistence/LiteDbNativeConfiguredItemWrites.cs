using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

internal sealed record NativeConfiguredItemAdmission(NativeConfiguredItemWriteReview Review, NativeEditOutboxEntry Entry);

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string NativeConfiguredReviewField = "ConfiguredItemReview";

    internal Task<Outcome<NativeConfiguredItemAdmission?>> ReadConfiguredItemWriteAsync(NativeReferenceMigrationScope scope,
        NativeLibraryBinding binding, Guid agreement, Guid origin, Guid operation, CommitNativeConfiguredItemWrite intent,
        CancellationToken token) => OnLaneAsync(() =>
    {
        var key = new NativeEditOutboxKey(binding.LibraryId, origin, operation);
        var read = ReadConfiguredItemWrite(key);
        return read switch
        {
            Outcome<NativeConfiguredItemAdmission?>.Success { Value: { } admitted } when admitted.Review.Binding != binding ||
                admitted.Entry.Approval.Intent.Key.AgreementId != agreement || admitted.Review.StableItemId != intent.StableItemId ||
                admitted.Review.ReviewId != (intent.ReviewId ?? Guid.Empty) ||
                !string.Equals(admitted.Review.Plan.Proposed.Title, intent.Title, StringComparison.Ordinal) =>
                ConfiguredWriteConflict("native-configured-item-operation-reused"),
            Outcome<NativeConfiguredItemAdmission?>.Success { Value: { Entry.AcceptedNativeRevision: null } }
                when !MatchesConfiguredItemBinding(scope, binding, origin, agreement) =>
                ConfiguredWriteConflict("native-configured-item-owner-changed"),
            _ => read
        };
    }, token);

    internal Task<Outcome<NativeConfiguredItemAdmission>> AdmitConfiguredItemWriteAsync(NativeReferenceMigrationScope scope, Guid origin,
        Guid agreement, Guid operation, NativeConfiguredItemWriteReview review, CancellationToken token) => OnLaneAsync(() => Transact(() =>
    {
        var binding = review.Binding;
        var key = new NativeEditOutboxKey(binding.LibraryId, origin, operation);
        if (!MatchesConfiguredItemBinding(scope, binding, origin, agreement))
            return ConfiguredWriteConflict<NativeConfiguredItemAdmission>("native-configured-item-owner-changed");
        var prior = ReadConfiguredItemWrite(key);
        if (prior is not Outcome<NativeConfiguredItemAdmission?>.Success saved)
            return NativeBaselineFailure<NativeConfiguredItemAdmission?, NativeConfiguredItemAdmission>(prior);
        if (saved.Value is { } priorApproval)
            return ConfiguredReviewJson(priorApproval.Review) == ConfiguredReviewJson(review)
                ? new Outcome<NativeConfiguredItemAdmission>.Success(priorApproval)
                : ConfiguredWriteConflict<NativeConfiguredItemAdmission>("native-configured-item-operation-reused");
        var currentDefaults = ReadNativeImportDefault(binding);
        if (currentDefaults is not Outcome<StoredNativeImportDefault>.Success { Value.Revision: var currentRevision } ||
            currentRevision != review.ImportDefaultsRevision)
            return ConfiguredWriteConflict<NativeConfiguredItemAdmission>("native-configured-item-import-default-changed");
        var intent = ConfiguredIntent(review, key, agreement);
        var approval = new NativeApprovedOperation(intent, NativeApprovalDigest.Compute(intent));
        if (!NativeApplyJournalStorage.ValidApproval(approval) || !MatchesDesktopNativeApplyOwner(intent) ||
            NativeOutboxLocations(intent) is not { } locations)
            return ConfiguredWriteConflict<NativeConfiguredItemAdmission>("native-configured-item-revision-changed");
        var entry = new NativeEditOutboxEntry(key, Guid.Empty, Guid.Empty, operation, approval, locations, null, null);
        var row = WritePreparedNativeEdit(entry, 0, new(binding.LibraryId, origin), directLocalApproval: true);
        row["Intent"][NativeConfiguredReviewField] = ConfiguredReviewJson(review);
        database.GetCollection<BsonDocument>(NativeEditOutboxCollection).Insert(row);
        return new Outcome<NativeConfiguredItemAdmission>.Success(new(review, entry));
    }, token), token);

    internal static NativeApplyIntent ConfiguredIntent(NativeConfiguredItemWriteReview review, NativeEditOutboxKey key, Guid agreement) =>
        new(1, new(key.LibraryId, agreement, key.OriginInstanceId, key.OperationId), review.Binding.LocalCatalogId,
            NativeEntityKind.Item, review.StableItemId, review.Plan.Before, review.Plan.Proposed, null, review.NativeRevision,
            Configuration: review.Plan.Policy);

    private bool MatchesConfiguredItemBinding(NativeReferenceMigrationScope scope, NativeLibraryBinding binding, Guid origin, Guid agreement)
    {
        if (database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(scope.ProfileId) is { } row && ReadNativeBinding(row) is { } local)
            return local == binding && agreement == local.LocalCatalogId;
        return ReadSelectedRegisteredNativeReplica(scope.LegacyLibraryId, origin) is Outcome<SelectedRegisteredNativeReplica?>.Success
                { Value: { } registered } && registered.Binding == binding && registered.AgreementId == agreement &&
            !IsRegisteredNativeReplicaRevoked(binding.LibraryId, agreement, origin);
    }

    private Outcome<NativeConfiguredItemAdmission?> ReadConfiguredItemWrite(NativeEditOutboxKey key)
    {
        var row = database.GetCollection<BsonDocument>(NativeEditOutboxCollection).FindById(NativeOutboxId(key));
        if (row is null)
            return new Outcome<NativeConfiguredItemAdmission?>.Success(null);
        if (!row["Intent"].IsDocument || !row["Intent"][NativeConfiguredReviewField].IsString)
            return ConfiguredWriteConflict("native-configured-item-operation-reused");
        var entry = ReadNativeOutboxEntry(row);
        var review = JsonSerializer.Deserialize(row["Intent"][NativeConfiguredReviewField].AsString,
            NativeConfiguredItemWriteJson.Default.NativeConfiguredItemWriteReview);
        return review is null || entry.Key != key ||
            NativeApprovalDigest.Compute(ConfiguredIntent(review, key, entry.Approval.Intent.Key.AgreementId)) != entry.Approval.ApprovedIntentDigest
            ? ConfiguredWriteConflict("native-configured-item-owner-receipt-invalid")
            : new Outcome<NativeConfiguredItemAdmission?>.Success(new(review, entry));
    }

    private static string ConfiguredReviewJson(NativeConfiguredItemWriteReview review) =>
        JsonSerializer.Serialize(review, NativeConfiguredItemWriteJson.Default.NativeConfiguredItemWriteReview);

    private static Outcome<NativeConfiguredItemAdmission?> ConfiguredWriteConflict(string code) =>
        ConfiguredWriteConflict<NativeConfiguredItemAdmission?>(code);

    private static Outcome<T> ConfiguredWriteConflict<T>(string code) => new Outcome<T>.Conflict(code, null);
}

[JsonSerializable(typeof(NativeConfiguredItemWriteReview))]
internal sealed partial class NativeConfiguredItemWriteJson : JsonSerializerContext;
