using System.Security.Cryptography;
using BeetsMan.Native.Persistence;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

/// <summary>Retains independently verified Registered edit audio progress under the original native publication.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-durable-reconciliation require a current scoped grant on every read and write.</remarks>
public sealed partial class LiteDbHostPlaylistStore : IHostRegisteredEditMediaStore
{
    private const string RegisteredEditMediaReceipt = "RegisteredNativeEditMedia";
    private static readonly string EmptyRegisteredMediaDigest = Convert.ToHexString(SHA256.HashData(ReadOnlySpan<byte>.Empty));

    Task<HostOutcome<HostRegisteredEditMediaCheckpoint>> IHostRegisteredEditMediaStore.ReadAsync(RegisteredNativeEditAccess access,
        RegisteredNativeEditMediaReference reference, AuthenticatedHostInstance caller, bool author, CancellationToken token) =>
        ExecuteAsync<HostRegisteredEditMediaCheckpoint>(_ => ReadRegisteredEditMedia(access, reference, caller, author), token);

    Task<HostOutcome<HostRegisteredEditMediaCheckpoint>> IHostRegisteredEditMediaStore.SaveAsync(RegisteredNativeEditAccess access,
        RegisteredNativeEditMediaReference reference, AuthenticatedHostInstance caller, HostRegisteredEditMediaCheckpoint before,
        HostRegisteredEditMediaCheckpoint after, CancellationToken token) =>
        ExecuteAsync<HostRegisteredEditMediaCheckpoint>(_ => SaveRegisteredEditMedia(access, reference, caller, before, after), token);

    /// <summary>Finds the latest applicable edit media at the exact authorized catalog baseline checkpoint.</summary>
    Task<HostOutcome<IReadOnlyList<HostRegisteredEditMediaCheckpoint>>> IHostRegisteredEditMediaStore.ReadBaselineSourcesAsync(
        RegisteredNativeReplicaAudioRequest request, long checkpoint, AuthenticatedHostInstance caller, CancellationToken token) =>
        ExecuteAsync<IReadOnlyList<HostRegisteredEditMediaCheckpoint>>(_ => ReadRegisteredEditBaselineSources(request, checkpoint, caller, token), token);

    private HostOutcome<IReadOnlyList<HostRegisteredEditMediaCheckpoint>> ReadRegisteredEditBaselineSources(
        RegisteredNativeReplicaAudioRequest request, long checkpoint, AuthenticatedHostInstance caller, CancellationToken token)
    {
        var authorized = RegisteredAudioAuthorization(request, caller);
        if (authorized is not HostOutcome<bool>.Success)
            return authorized.PropagateFailure<IReadOnlyList<HostRegisteredEditMediaCheckpoint>>();
        var baseline = request.Scope.Baseline;
        var terms = new NativeReplicaEnrollmentAccess(baseline.LibraryId, baseline.AgreementId, request.AgreementRevision, request.ScopeDigest);
        var pinned = ReadNativeBaselinePin(terms, baseline.OperationId, caller);
        if (pinned is not HostOutcome<HostNativeBaselinePin?>.Success { Value: { } pin } || pin.StartingCheckpoint != checkpoint)
            return new HostOutcome<IReadOnlyList<HostRegisteredEditMediaCheckpoint>>.Rejected("registered-edit-media-baseline-changed", Conflict: true);

        var current = new Dictionary<Guid, HostRegisteredEditMediaCheckpoint>();
        var journals = database.GetCollection<BsonDocument>("native_apply_journal");
        var receipts = database.GetCollection<BsonDocument>("operation_receipts");
        var rows = journals.Find(Query.And(Query.EQ("LibraryId", baseline.LibraryId), Query.EQ("State", nameof(NativeApplyState.Applied))));
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (ReadRegisteredSourceEnvelope(row) is not { Edit.ImportMedia: { } media } source)
                continue;
            var operation = RegisteredNativeHostEditKey(source);
            var result = new NativeApplyJournalStorage(database, isHost: true).Read(operation);
            var receipt = receipts.FindById(OperationId(new HostOperationKey(operation.OriginInstanceId, operation.OperationId)));
            if (result.Value is not { State: NativeApplyState.Applied } observed ||
                ReadRegisteredNativeEditReceipt(receipt, source, observed) is not { } committed || committed.HostPosition > checkpoint)
                continue;
            var item = source.Edit.Approval.Intent.StableEntityId;
            if (current.TryGetValue(item, out var old) && old.Progress.Reference.Metadata.HostPosition >= committed.HostPosition)
                continue;
            var reference = new RegisteredNativeEditMediaReference(committed, item, media);
            var progress = ReadRegisteredEditMediaCheckpoint(receipts.FindById(RegisteredMediaOperationId(reference)), reference)
                ?? new(new(reference, 0, EmptyRegisteredMediaDigest, false), null, []);
            current[item] = progress;
        }
        return new HostOutcome<IReadOnlyList<HostRegisteredEditMediaCheckpoint>>.Success([.. current.Values]);
    }

    /// <summary>Checks the durable native receipt even after the receiving metadata cursor has moved past that position.</summary>
    private HostOutcome<HostRegisteredEditMediaCheckpoint> ReadRegisteredEditMedia(RegisteredNativeEditAccess access,
        RegisteredNativeEditMediaReference reference, AuthenticatedHostInstance caller, bool author)
    {
        if (!RegisteredNativeEditMediaProtocol.IsReference(reference) || access?.Enrollment is not { } enrollment ||
            enrollment.LibraryId != caller.LibraryId || reference.Metadata.LibraryId != caller.LibraryId)
            return InvalidRegisteredMedia("registered-edit-media-scope-invalid");
        var granted = CheckRegisteredNativeEditAccess(access, caller, allowNewClaim: false);
        if (granted is not HostOutcome<bool>.Success)
            return granted.PropagateFailure<HostRegisteredEditMediaCheckpoint>();
        var receipt = reference.Metadata;
        var key = new NativeReplicaOperationKey(receipt.LibraryId, receipt.AgreementId, receipt.OriginInstanceId, receipt.OperationId);
        var stored = database.GetCollection<BsonDocument>("native_apply_journal").FindById(RegisteredNativeEditJournalKey(key));
        var edits = database.GetCollection<BsonDocument>("operation_receipts");
        if (stored is null || ReadRegisteredSourceEnvelope(stored) is not { } source ||
            new NativeApplyJournalStorage(database, isHost: true).Read(key).Value is not { State: NativeApplyState.Applied } applied ||
            !Equals(ReadRegisteredNativeEditReceipt(edits.FindById(OperationId(new HostOperationKey(key.OriginInstanceId, key.OperationId))), source, applied), receipt) ||
            source.Edit.Approval.Intent.StableEntityId != reference.StableItemId || source.Edit.ImportMedia != reference.Media ||
            (author ? key.OriginInstanceId != caller.InstanceId || source.Access != access : receipt.HostPosition <= access.StartingCheckpoint))
            return InvalidRegisteredMedia("registered-edit-media-publication-unavailable");
        var row = edits.FindById(RegisteredMediaOperationId(reference));
        if (row is null)
            return new HostOutcome<HostRegisteredEditMediaCheckpoint>.Success(new(new(reference, 0, EmptyRegisteredMediaDigest, false), null, []));
        return ReadRegisteredEditMediaCheckpoint(row, reference) is { } checkpoint
            ? new HostOutcome<HostRegisteredEditMediaCheckpoint>.Success(checkpoint)
            : new HostOutcome<HostRegisteredEditMediaCheckpoint>.Unavailable("registered-edit-media-checkpoint-invalid");
    }

    /// <summary>Stores the next independently verified prefix under the live author approval.</summary>
    private HostOutcome<HostRegisteredEditMediaCheckpoint> SaveRegisteredEditMedia(RegisteredNativeEditAccess access,
        RegisteredNativeEditMediaReference reference, AuthenticatedHostInstance caller, HostRegisteredEditMediaCheckpoint before,
        HostRegisteredEditMediaCheckpoint after)
    {
        var loaded = ReadRegisteredEditMedia(access, reference, caller, author: true);
        if (loaded is not HostOutcome<HostRegisteredEditMediaCheckpoint>.Success { Value: var current })
            return loaded;
        if (!current.Matches(before) || before.Progress.Complete || string.IsNullOrWhiteSpace(after.FileIdentity) ||
            before.FileIdentity is not null && !string.Equals(before.FileIdentity, after.FileIdentity, StringComparison.Ordinal) ||
            !RegisteredNativeEditMediaProtocol.IsProgress(reference, after.Progress) || !after.HasRangeCount() ||
            !after.RangeDigests.AsSpan().StartsWith(before.RangeDigests) ||
            after.Progress.VerifiedBytes - before.Progress.VerifiedBytes != Math.Min(NativeReplicaMedia.RangeBytes, reference.Media.Length - before.Progress.VerifiedBytes))
            return InvalidRegisteredMedia("registered-edit-media-checkpoint-changed");
        var operation = RegisteredNativeEditMediaProtocol.TransferId(reference);
        var table = database.GetCollection<BsonDocument>("operation_receipts");
        var receipt = reference.Metadata;
        table.Upsert(new BsonDocument
        {
            ["_id"] = RegisteredMediaOperationId(reference), ["LibraryId"] = receipt.LibraryId, ["AgreementId"] = receipt.AgreementId,
            ["OriginInstanceId"] = receipt.OriginInstanceId, ["OperationId"] = operation, ["IntentFingerprint"] = reference.Media.Sha256,
            ["Receipt"] = new BsonDocument
            {
                ["Type"] = RegisteredEditMediaReceipt, ["Version"] = 1, ["FileIdentity"] = after.FileIdentity, ["RangeDigests"] = after.RangeDigests,
                ["Progress"] = JsonSerializer.Serialize(after.Progress, RegisteredNativeEditMediaJson.Default.RegisteredNativeEditMediaProgress)
            }
        });
        return ReadRegisteredEditMediaCheckpoint(table.FindById(RegisteredMediaOperationId(reference)), reference) is { } verified && verified.Matches(after)
            ? new HostOutcome<HostRegisteredEditMediaCheckpoint>.Success(after)
            : new HostOutcome<HostRegisteredEditMediaCheckpoint>.Unavailable("registered-edit-media-checkpoint-readback-failed");
    }

    /// <summary>Reopens a typed checkpoint only for the exact original generation and contained file identity.</summary>
    private static HostRegisteredEditMediaCheckpoint? ReadRegisteredEditMediaCheckpoint(BsonDocument? row, RegisteredNativeEditMediaReference reference)
    {
        var receipt = reference.Metadata;
        if (row is null || !row["Receipt"].IsDocument || !row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != receipt.LibraryId ||
            !row["AgreementId"].IsGuid || row["AgreementId"].AsGuid != receipt.AgreementId ||
            !row["OriginInstanceId"].IsGuid || row["OriginInstanceId"].AsGuid != receipt.OriginInstanceId ||
            !row["OperationId"].IsGuid || row["OperationId"].AsGuid != RegisteredNativeEditMediaProtocol.TransferId(reference) ||
            !string.Equals(Text(row, "IntentFingerprint"), reference.Media.Sha256, StringComparison.Ordinal))
            return null;
        var data = row["Receipt"].AsDocument;
        if (!string.Equals(Text(data, "Type"), RegisteredEditMediaReceipt, StringComparison.Ordinal) ||
            !data["Version"].IsInt32 || data["Version"].AsInt32 != 1 ||
            Text(data, "FileIdentity") is not { Length: > 0 } identity || Text(data, "Progress") is not { } json || !data["RangeDigests"].IsBinary)
            return null;
        var progress = ReadRegisteredNativeEditJson(json, RegisteredNativeEditMediaJson.Default.RegisteredNativeEditMediaProgress);
        if (progress is null || progress.VerifiedBytes <= 0 || !RegisteredNativeEditMediaProtocol.IsProgress(reference, progress))
            return null;
        var checkpoint = new HostRegisteredEditMediaCheckpoint(progress, identity, data["RangeDigests"].AsBinary);
        return checkpoint.HasRangeCount() ? checkpoint : null;
    }

    private static string RegisteredMediaOperationId(RegisteredNativeEditMediaReference reference) => OperationId(
        new HostOperationKey(reference.Metadata.OriginInstanceId, RegisteredNativeEditMediaProtocol.TransferId(reference)));

    private static HostOutcome<HostRegisteredEditMediaCheckpoint> InvalidRegisteredMedia(string code) =>
        new HostOutcome<HostRegisteredEditMediaCheckpoint>.Rejected(code, Conflict: true);
}
