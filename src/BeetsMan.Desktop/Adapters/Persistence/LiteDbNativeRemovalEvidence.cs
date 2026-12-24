using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private sealed record NativeRemovalEnvelope(NativeRemovalPreview Preview, BsonDocument Payload);

    /// <summary>Reads one exact ordinary job and checks its preview, scope, local binding and owning effect proofs together.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation refuses missing children or detached file proof on recovery.</remarks>
    private Outcome<NativeRemovalWork?> ReadScopedNativeRemoval(DirectPeerAgreements repository, LibraryBatchScope scope, Guid operation,
        bool writable, CancellationToken token)
    {
        if (!ValidRemovalOwnerScope(scope) || operation == Guid.Empty)
            return InvalidNativeOutbox<NativeRemovalWork?>("native-removal-job-scope-invalid");
        var row = PendingRecords().FindById(NativeRemovalJobKey(scope, operation));
        if (row is null)
            return new Outcome<NativeRemovalWork?>.Success(null);
        if (ReadNativeRemovalEnvelope(row, scope, operation, isPreview: false) is not { } job)
            return NativeRemovalDamaged<NativeRemovalWork?>();
        var preview = job.Preview;
        var authorized = AuthorizeNativeRemoval(repository, preview, writable, token);
        if (authorized is not Outcome<NativeLibraryBinding>.Success { Value: var binding })
            return NativeBaselineFailure<NativeLibraryBinding, NativeRemovalWork?>(authorized);
        if (!NativeRemovalBindingMatches(job.Payload, binding))
            return NativeRemovalChanged<NativeRemovalWork?>("native-removal-binding-changed");
        if (!HasOriginalNativeRemovalApproval(preview, operation, job.Payload))
            return NativeRemovalDamaged<NativeRemovalWork?>();
        var completed = RegisteredRevocationText(row, "State", "Completed");
        var outbox = database.GetCollection<BsonDocument>(NativeEditOutboxCollection);
        var catalog = ImmutableArray.CreateBuilder<NativeEditOutboxEntry>(preview.Entries.Length);
        foreach (var approved in preview.Effects(operation))
        {
            token.ThrowIfCancellationRequested();
            var key = new NativeEditOutboxKey(scope.LibraryId, scope.OriginInstanceId, approved.Key.OperationId);
            if (outbox.FindById(NativeOutboxId(key)) is not { } effect || !effect["Intent"].IsDocument ||
                !NativeBaselineGuid(effect["Intent"][NativeRemovalParentMarker], operation) ||
                !effect["DeliveryState"].IsDocument || !effect["DeliveryState"]["State"].IsString || !effect["DeliveryState"]["Agreements"].IsArray)
                return NativeRemovalDamaged<NativeRemovalWork?>();
            var state = effect["DeliveryState"]["State"].AsString;
            if (completed ? state != "Deliverable" : state is not ("Prepared" or "Accepted") || effect["DeliveryState"]["Agreements"].AsArray.Count != 0)
                return NativeRemovalDamaged<NativeRemovalWork?>();
            var entry = ReadNativeOutboxEntry(effect);
            if (!NativeRemovalChildMatches(entry, preview, operation, approved) || entry.Locations != RemovalLocations(binding) ||
                entry.Readback is not null && !entry.Readback.WasRemoved)
                return NativeRemovalDamaged<NativeRemovalWork?>();
            catalog.Add(entry);
        }
        if (catalog.Count != preview.Entries.Length || !job.Payload["VerifiedAudio"].IsArray ||
            !ReadNativeRemovalAudioProofs(job.Payload["VerifiedAudio"].AsArray, preview, out var confirmed))
            return NativeRemovalDamaged<NativeRemovalWork?>();
        var code = job.Payload["PendingCode"];
        var retryable = job.Payload["Retryable"];
        if (!(code.IsNull && retryable.IsNull || code.IsString && ValidNativeRemovalIssue(code.AsString) && retryable.IsBoolean) ||
            confirmed.Length > 0 && catalog.Any(entry => entry.AcceptedNativeRevision is null) ||
            completed && (!code.IsNull || confirmed.Length != preview.Entries.Count(entry => entry.Audio is not null)))
            return NativeRemovalDamaged<NativeRemovalWork?>();
        return new Outcome<NativeRemovalWork?>.Success(new(preview, operation, catalog.MoveToImmutable(), confirmed, completed,
            code.IsNull ? null : code.AsString, !completed && (retryable.IsNull || retryable.AsBoolean)));
    }

    /// <summary>Validates exclusive ownership of one removal child before the ordinary outbox accepts its independent native readback.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories prohibits converting the independently sealed parent into an auto-released tag edit.</remarks>
    private bool HasNativeRemovalChildApproval(BsonDocument details, NativeEditOutboxEntry entry)
    {
        if (!NativeBaselineGuid(details[NativeRemovalParentMarker], entry.ApprovalOperationId) ||
            entry.ApprovalOperationId == Guid.Empty || entry.BatchId != Guid.Empty || !details["DirectPeerBatch"].IsBoolean ||
            !details["NativeDirectCatalog"].IsBoolean)
            return false;
        var intent = entry.Approval.Intent;
        var scope = new LibraryBatchScope(entry.Key.LibraryId, entry.Key.OriginInstanceId)
        {
            IsDirectPeer = details["DirectPeerBatch"].AsBoolean,
            NativeDirectCatalog = details["NativeDirectCatalog"].AsBoolean ? new(intent.Key.AgreementId, intent.LocalCatalogId) : null
        };
        var operation = entry.ApprovalOperationId;
        var saved = PendingRecords().FindById(NativeRemovalJobKey(scope, operation));
        if (saved is null || !RegisteredRevocationText(saved, "State", "Prepared") ||
            ReadNativeRemovalEnvelope(saved, scope, operation, isPreview: false) is not { } job ||
            !HasOriginalNativeRemovalApproval(job.Preview, operation, job.Payload) ||
            !job.Preview.Effects(operation).Any(effect => effect.Key == intent.Key && NativeRemovalChildMatches(entry, job.Preview, operation, effect)))
            return false;
        var repository = new DirectPeerAgreements(database);
        try
        {
            return AuthorizeNativeRemoval(repository, job.Preview, writable: true, CancellationToken.None) is Outcome<NativeLibraryBinding>.Success { Value: var binding } &&
                NativeRemovalBindingMatches(job.Payload, binding) && entry.Locations == RemovalLocations(binding);
        }
        finally { repository.Close(); }
    }

    /// <summary>Confirms that the exact prior preview was consumed once by this parent operation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review requires the preview and actual committed approval, not just a supplied PlanId.</remarks>
    private bool HasOriginalNativeRemovalApproval(NativeRemovalPreview preview, Guid operation, BsonDocument payload)
    {
        var original = PendingRecords().FindById(NativeRemovalPreviewKey(preview.Scope, preview.Plan.PlanId));
        return original is not null && RegisteredRevocationText(original, "State", "Approved") &&
            NativeBaselineGuid(original["ApprovalOperationId"], operation) &&
            ReadNativeRemovalEnvelope(original, preview.Scope, preview.Plan.PlanId, isPreview: true) is { } prior &&
            prior.Payload["Ownership"].Equals(payload["Ownership"]) && prior.Preview.Matches(preview, operation) &&
            WithBatchRepository(batch => batch.IsDirect(preview.Scope, operation));
    }

    /// <summary>Confirms exact selected native consent, snapshot, paths and local actor before preparing or reopening effects.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment pins removal to an admitted Registered or Direct catalog only.</remarks>
    private Outcome<NativeLibraryBinding> AuthorizeNativeRemoval(DirectPeerAgreements repository, NativeRemovalPreview preview, bool writable,
        CancellationToken token)
    {
        var scope = preview.Scope;
        if (scope.NativeDirectCatalog is { } target)
        {
            var found = ResolveDirectNativeCatalog(repository, target, writable, token);
            if (found is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var selected })
                return NativeBaselineFailure<SelectedDirectNativeCatalog?, NativeLibraryBinding>(found);
            return selected is not null && selected.SnapshotId == preview.SnapshotId && selected.LocalInstanceId == scope.OriginInstanceId &&
                selected.Binding.LibraryId == scope.LibraryId && selected.Binding.LocalCatalogId == preview.LocalCatalogId
                ? new Outcome<NativeLibraryBinding>.Success(selected.Binding) : NativeRemovalChanged<NativeLibraryBinding>("native-removal-binding-changed");
        }
        if (writable && IsRegisteredNativeReplicaRevoked(scope.LibraryId, preview.AgreementId, scope.OriginInstanceId))
            return NativeRemovalChanged<NativeLibraryBinding>("native-registered-agreement-revoked");
        var registered = ReadSelectedRegisteredNativeReplica(scope.LibraryId, scope.OriginInstanceId);
        if (registered is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: var bound })
            return NativeBaselineFailure<SelectedRegisteredNativeReplica?, NativeLibraryBinding>(registered);
        return bound is not null && bound.AgreementId == preview.AgreementId && bound.SnapshotId == preview.SnapshotId &&
            bound.Binding.LibraryId == scope.LibraryId && bound.Binding.LocalCatalogId == preview.LocalCatalogId
            ? new Outcome<NativeLibraryBinding>.Success(bound.Binding) : NativeRemovalChanged<NativeLibraryBinding>("native-removal-binding-changed");
    }

    /// <summary>Parses and authenticates the retained preview digest and exact ordinary operation envelope.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories separates the outer owner key from the immutable reviewed selection.</remarks>
    private static NativeRemovalEnvelope? ReadNativeRemovalEnvelope(BsonDocument row, LibraryBatchScope scope, Guid operation, bool isPreview)
    {
        if (!RegisteredRevocationText(row, "_id", isPreview ? NativeRemovalPreviewKey(scope, operation) : NativeRemovalJobKey(scope, operation)) ||
            !RegisteredRevocationText(row, "CommandType", isPreview ? NativeRemovalPreviewCommand : NativeRemovalCommand) ||
            !NativeBaselineGuid(row["LibraryId"], scope.LibraryId) || !NativeBaselineGuid(row["OriginInstanceId"], scope.OriginInstanceId) ||
            !NativeBaselineGuid(row["OperationId"], operation) || !row["Payload"].IsDocument || !row["State"].IsString ||
            (isPreview ? row["State"].AsString is not ("Reviewed" or "Approved") : row["State"].AsString is not ("Prepared" or "Completed")))
            return null;
        var payload = row["Payload"].AsDocument;
        if (!payload["Version"].IsInt32 || payload["Version"].AsInt32 != 1 || !payload["Preview"].IsString || !payload["Ownership"].IsDocument ||
            !payload["DirectPeer"].IsBoolean || payload["DirectPeer"].AsBoolean != scope.IsDirectPeer ||
            !RegisteredRevocationText(row, "IntentDigest", NativeRemovalProofDigest(payload["Preview"].AsString)))
            return null;
        NativeRemovalPreview? parsed;
        try { parsed = JsonSerializer.Deserialize(payload["Preview"].AsString, NativeRemovalEvidenceJson.Default.NativeRemovalPreview); }
        catch (JsonException) { return null; }
        return ValidNativeRemovalPreview(parsed) && parsed!.Scope == scope && (!isPreview || parsed.Plan.PlanId == operation) &&
            NativeBaselineGuid(row["AgreementId"], parsed.AgreementId) && NativeBaselineGuid(payload["Ownership"]["LocalCatalogId"], parsed.LocalCatalogId)
            ? new(parsed, payload) : null;
    }

    /// <summary>Stores exact native and optional local-file preview evidence under the existing Desktop pending-operation owner.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities does not expose file proofs inside any peer delivery payload.</remarks>
    private static BsonDocument WriteNativeRemovalEnvelope(string id, NativeRemovalPreview preview, Guid operation, string state,
        string type, NativeLibraryBinding binding)
    {
        var encoded = JsonSerializer.Serialize(preview, NativeRemovalEvidenceJson.Default.NativeRemovalPreview);
        return new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = preview.Scope.LibraryId, ["AgreementId"] = preview.AgreementId,
            ["OriginInstanceId"] = preview.Scope.OriginInstanceId, ["OperationId"] = operation, ["CommandType"] = type,
            ["State"] = state, ["IntentDigest"] = NativeRemovalProofDigest(encoded),
            ["Payload"] = new BsonDocument
            {
                ["Version"] = 1, ["Preview"] = encoded, ["DirectPeer"] = preview.Scope.IsDirectPeer, ["Ownership"] = WriteNativeRemovalBinding(binding)
            }
        };
    }

    private static BsonDocument WriteNativeRemovalBinding(NativeLibraryBinding binding) => new()
    {
        ["ProfileId"] = binding.ProfileId, ["LocalCatalogId"] = binding.LocalCatalogId, ["Revision"] = binding.Revision,
        ["ConfigPath"] = binding.ConfigPath, ["CatalogPath"] = binding.CatalogPath, ["MusicRoot"] = binding.MusicRoot
    };

    private static bool NativeRemovalBindingMatches(BsonDocument payload, NativeLibraryBinding binding) =>
        payload["Ownership"].IsDocument && payload["Ownership"].AsDocument.Equals(WriteNativeRemovalBinding(binding));

    private static NativeLibraryLocations RemovalLocations(NativeLibraryBinding binding) => new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot);

    /// <summary>Matches a child's exact deterministic operation, approved before values, and original parent plan.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation forbids file-bearing edits from entering peer outbox work.</remarks>
    private static bool NativeRemovalChildMatches(NativeEditOutboxEntry entry, NativeRemovalPreview preview, Guid parent, NativeApplyIntent expected) =>
        entry.BatchId == Guid.Empty && entry.ReviewId == preview.Plan.PlanId && entry.ApprovalOperationId == parent &&
        entry.Approval.Intent.Key == expected.Key && NativeMetadataReplicaValues.IsCatalogOnlyIntent(entry.Approval.Intent) &&
        entry.Approval.ApprovedIntentDigest == NativeApprovalDigest.Compute(expected);

    /// <summary>Verifies every stored positive physical readback against the original locally approved bytes and file identity.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review refuses checked-off paths lacking original exact evidence.</remarks>
    private static bool ReadNativeRemovalAudioProofs(BsonArray rows, NativeRemovalPreview preview, out ImmutableArray<Guid> trackIds)
    {
        var expected = preview.Entries.Where(entry => entry.Audio is not null).ToDictionary(entry => entry.TrackId, entry => entry.Audio!);
        var result = ImmutableArray.CreateBuilder<Guid>(rows.Count);
        trackIds = [];
        foreach (var row in rows)
        {
            if (!row.IsDocument || !row["TrackId"].IsGuid || !expected.Remove(row["TrackId"].AsGuid, out var exact) ||
                !row.AsDocument.Equals(WriteNativeRemovalAudioProof(row["TrackId"].AsGuid, exact)))
                return false;
            result.Add(row["TrackId"].AsGuid);
        }
        trackIds = result.MoveToImmutable();
        return true;
    }

    private static BsonDocument WriteNativeRemovalAudioProof(Guid track, NativeLocalAudioFingerprint file) => new()
    {
        ["TrackId"] = track, ["RelativePath"] = file.RelativePath, ["Length"] = file.Length, ["Sha256"] = file.Sha256, ["FileIdentity"] = file.FileIdentity
    };

    private static void ClearNativeRemovalIssue(BsonDocument row)
    {
        row["Payload"].AsDocument.Remove("PendingCode");
        row["Payload"].AsDocument.Remove("Retryable");
    }

    private static bool MatchingNativeRemovalRoute(BsonDocument row, LibraryBatchScope scope) =>
        (!row["Payload"].IsDocument || !row["Payload"]["DirectPeer"].IsBoolean || row["Payload"]["DirectPeer"].AsBoolean == scope.IsDirectPeer) &&
        (scope.NativeDirectCatalog is not { } direct || !row["AgreementId"].IsGuid || NativeBaselineGuid(row["AgreementId"], direct.AgreementId));

    private static bool ValidNativeRemovalPreview(NativeRemovalPreview? preview) =>
        preview is { Plan: not null } && preview.IsExact() && preview.Entries.All(entry => entry.Audio is null or { Length: > 0 });

    private static bool ValidRemovalOwnerScope(LibraryBatchScope scope) =>
        scope.LibraryId != Guid.Empty && scope.OriginInstanceId != Guid.Empty && scope.IsDirectPeer == scope.NativeDirectCatalog.HasValue;

    private static bool ValidNativeRemovalIssue(string? code) => code is { Length: > 0 and <= 120 } &&
        code.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private static string NativeRemovalProofDigest(string preview) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(preview)));
    private static string NativeRemovalPreviewKey(LibraryBatchScope scope, Guid plan) => $"native-removal-preview/{scope.LibraryId:N}/{scope.OriginInstanceId:N}/{plan:N}";
    private static string NativeRemovalJobKey(LibraryBatchScope scope, Guid operation) => $"native-removal/{scope.LibraryId:N}/{scope.OriginInstanceId:N}/{operation:N}";
    private static Outcome<T> NativeRemovalChanged<T>(string code) => new Outcome<T>.Conflict(code, null);
    private static Outcome<T> NativeRemovalDamaged<T>() => new Outcome<T>.DependencyFailure("native-removal-receipt-unavailable", false);
}

[JsonSerializable(typeof(NativeRemovalPreview))]
internal sealed partial class NativeRemovalEvidenceJson : JsonSerializerContext;
