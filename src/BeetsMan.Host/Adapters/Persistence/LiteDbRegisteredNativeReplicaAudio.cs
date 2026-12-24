using System.Security.Cryptography;
using System.Text;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

/// <summary>Owns exact source audio admissions and independently measured file ranges for Registered Host replication.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-baseline-resume retain no audio authority before acknowledged metadata and live consent.</remarks>
public sealed partial class LiteDbHostPlaylistStore : IHostRegisteredNativeReplicaAudioStore
{
    private const string RegisteredNativeAudioReceipt = "RegisteredNativeReplicaAudio";
    private const string RegisteredNativeAudioSourceFiles = "registered_native_media_sources";

    /// <inheritdoc />
    Task<HostOutcome<bool>> IHostRegisteredNativeReplicaAudioStore.AuthorizeRegisteredAudioAsync(RegisteredNativeReplicaAudioRequest request,
        AuthenticatedHostInstance caller, CancellationToken token) => OnLaneAsync(() => RegisteredAudioAuthorization(request, caller), token);

    /// <inheritdoc />
    Task<HostOutcome<NativeApprovedReplicaMedia?>> IHostRegisteredNativeReplicaAudioStore.ReadRegisteredAudioManifestAsync(
        RegisteredNativeReplicaAudioRequest request, AuthenticatedHostInstance caller, CancellationToken token) =>
        OnLaneAsync(() => ReadRegisteredAudioManifest(request, caller, token), token);

    /// <inheritdoc />
    Task<HostOutcome<NativeApprovedReplicaMedia>> IHostRegisteredNativeReplicaAudioStore.SaveRegisteredAudioManifestAsync(
        RegisteredNativeReplicaAudioRequest request, AuthenticatedHostInstance caller, IReadOnlyList<RegisteredNativeAudioSourceFile> files,
        CancellationToken token) => ExecuteAsync(_ => SaveRegisteredAudioManifest(request, caller, files, token), token);

    /// <inheritdoc />
    Task<HostOutcome<RegisteredNativeAudioSourceRange>> IHostRegisteredNativeReplicaAudioStore.ReadRegisteredAudioRangeAsync(
        RegisteredNativeReplicaAudioRangeRead request, Guid fileId, AuthenticatedHostInstance caller, CancellationToken token) =>
        OnLaneAsync(() => ReadRegisteredAudioRange(request, fileId, caller), token);

    private HostOutcome<bool> RegisteredAudioAuthorization(RegisteredNativeReplicaAudioRequest request, AuthenticatedHostInstance caller)
    {
        var baseline = request.Scope.Baseline;
        var access = new NativeReplicaEnrollmentAccess(baseline.LibraryId, baseline.AgreementId, request.AgreementRevision, request.ScopeDigest);
        var pinned = ReadNativeBaselinePin(access, baseline.OperationId, caller);
        if (pinned is not HostOutcome<HostNativeBaselinePin?>.Success { Value: var pin })
            return ForwardBaselineOutcome<HostNativeBaselinePin?, bool>(pinned);
        return pin is not null && pin.Scope == baseline && string.Equals(pin.Digest, request.Scope.SourceManifestDigest, StringComparison.Ordinal)
            ? new HostOutcome<bool>.Success(true)
            : new HostOutcome<bool>.Rejected("native-replica-audio-baseline-unavailable", Conflict: true);
    }

    private HostOutcome<NativeApprovedReplicaMedia?> ReadRegisteredAudioManifest(RegisteredNativeReplicaAudioRequest request,
        AuthenticatedHostInstance caller, CancellationToken token)
    {
        var pinned = ReadRegisteredAudioPin(request, caller);
        if (pinned is not HostOutcome<(string Digest, int Count)?>.Success { Value: var pin })
            return ForwardBaselineOutcome<(string Digest, int Count)?, NativeApprovedReplicaMedia?>(pinned);
        if (pin is not { } approved)
            return new HostOutcome<NativeApprovedReplicaMedia?>.Success(null);

        var scope = RegisteredAudioSourceScope(request, caller.InstanceId, approved.Digest);
        var files = new List<NativeReplicaMediaFile>();
        var table = database.GetCollection<BsonDocument>(RegisteredNativeAudioSourceFiles);
        foreach (var row in table.Find(Query.EQ("Owner", scope)).OrderBy(row => row["Ordinal"].AsInt32))
        {
            token.ThrowIfCancellationRequested();
            if (!row["Ordinal"].IsInt32 || row["Ordinal"].AsInt32 != files.Count || ReadRegisteredSourceFile(row, request) is not { } item)
                return new HostOutcome<NativeApprovedReplicaMedia?>.Unavailable("native-replica-audio-receipt-invalid");
            files.Add(item.File);
        }
        var manifest = new NativeApprovedReplicaMedia(new(1, request.Scope, files.ToArray()), approved.Digest);
        return files.Count == approved.Count && NativeReplicaMedia.IsApproved(manifest)
            ? new HostOutcome<NativeApprovedReplicaMedia?>.Success(manifest)
            : new HostOutcome<NativeApprovedReplicaMedia?>.Unavailable("native-replica-audio-receipt-invalid");
    }

    private HostOutcome<NativeApprovedReplicaMedia> SaveRegisteredAudioManifest(RegisteredNativeReplicaAudioRequest request,
        AuthenticatedHostInstance caller, IReadOnlyList<RegisteredNativeAudioSourceFile> files, CancellationToken token)
    {
        var pinned = ReadRegisteredAudioManifest(request, caller, token);
        if (pinned is not HostOutcome<NativeApprovedReplicaMedia?>.Success { Value: var existing })
            return ForwardBaselineOutcome<NativeApprovedReplicaMedia?, NativeApprovedReplicaMedia>(pinned);
        if (existing is not null)
            return new HostOutcome<NativeApprovedReplicaMedia>.Success(existing);

        var manifest = new NativeReplicaMediaManifest(1, request.Scope, [.. files.Select(source => source.File)]);
        var approval = new NativeApprovedReplicaMedia(manifest, NativeReplicaMedia.ComputeDigest(manifest));
        if (!NativeReplicaMedia.IsApproved(approval) || files.Any(source => source.File.FileId != NativeReplicaMedia.FileId(request.Scope,
            source.File.RelativePath) || !RegisteredAudioRangesMatch(source.File.Length, source.RangeDigests)))
            return new HostOutcome<NativeApprovedReplicaMedia>.Rejected("native-replica-audio-source-manifest-invalid");

        var table = database.GetCollection<BsonDocument>(RegisteredNativeAudioSourceFiles);
        var owner = RegisteredAudioSourceScope(request, caller.InstanceId, approval.ApprovedManifestDigest);
        for (var ordinal = 0; ordinal < files.Count; ordinal++)
        {
            token.ThrowIfCancellationRequested();
            var captured = files[ordinal];
            var file = captured.File;
            var row = new BsonDocument
            {
                ["_id"] = RegisteredAudioSourceKey(owner, file.FileId), ["Owner"] = owner, ["Ordinal"] = ordinal, ["FileId"] = file.FileId,
                ["RelativePath"] = file.RelativePath, ["Length"] = file.Length, ["Sha256"] = file.Sha256,
                ["StableItemIds"] = new BsonArray(file.StableItemIds.Select(item => new BsonValue(item))), ["RangeDigests"] = captured.RangeDigests
            };
            if (captured.Edited is { } edited)
                row["EditedSource"] = new BsonDocument
                {
                    ["Reference"] = JsonSerializer.Serialize(edited.Reference, RegisteredNativeEditMediaJson.Default.RegisteredNativeEditMediaReference),
                    ["FileIdentity"] = edited.FileIdentity
                };
            table.Insert(row);
        }

        var baseline = request.Scope.Baseline;
        var operation = RegisteredAudioOperationId(request, caller.InstanceId);
        database.GetCollection<BsonDocument>("operation_receipts").Insert(new BsonDocument
        {
            ["_id"] = OperationId(new HostOperationKey(caller.InstanceId, operation)), ["OriginInstanceId"] = caller.InstanceId,
            ["OperationId"] = operation, ["LibraryId"] = baseline.LibraryId, ["AgreementId"] = baseline.AgreementId,
            ["IntentFingerprint"] = approval.ApprovedManifestDigest,
            ["Receipt"] = new BsonDocument
            {
                ["Type"] = RegisteredNativeAudioReceipt, ["Version"] = 1, ["SnapshotId"] = baseline.OperationId,
                ["SourceInstanceId"] = baseline.OriginInstanceId, ["AgreementRevision"] = request.AgreementRevision,
                ["ScopeDigest"] = request.ScopeDigest, ["LocalCatalogId"] = request.Scope.LocalCatalogId,
                ["SourceManifestDigest"] = request.Scope.SourceManifestDigest, ["MetadataApprovalDigest"] = request.Scope.MetadataApprovalDigest,
                ["FileCount"] = files.Count
            }
        });
        return ReadRegisteredAudioManifest(request, caller, token) is HostOutcome<NativeApprovedReplicaMedia?>.Success { Value: { } recorded }
            ? new HostOutcome<NativeApprovedReplicaMedia>.Success(recorded)
            : new HostOutcome<NativeApprovedReplicaMedia>.Unavailable("native-replica-audio-receipt-readback-failed");
    }

    private HostOutcome<RegisteredNativeAudioSourceRange> ReadRegisteredAudioRange(RegisteredNativeReplicaAudioRangeRead read, Guid fileId,
        AuthenticatedHostInstance caller)
    {
        var request = read.Authority;
        var pinned = ReadRegisteredAudioPin(request, caller);
        if (pinned is not HostOutcome<(string Digest, int Count)?>.Success { Value: var pin })
            return ForwardBaselineOutcome<(string Digest, int Count)?, RegisteredNativeAudioSourceRange>(pinned);
        if (pin is not { } approval || !string.Equals(approval.Digest, read.ApprovedManifestDigest, StringComparison.Ordinal))
            return new HostOutcome<RegisteredNativeAudioSourceRange>.Rejected("native-replica-audio-manifest-changed", Conflict: true);
        var owner = RegisteredAudioSourceScope(request, caller.InstanceId, approval.Digest);
        var row = database.GetCollection<BsonDocument>(RegisteredNativeAudioSourceFiles).FindById(RegisteredAudioSourceKey(owner, fileId));
        if (row is null || !row["Owner"].IsDocument || !row["Owner"].AsDocument.Equals(owner) ||
            ReadRegisteredSourceFile(row, request) is not { } file || file.File.FileId != fileId)
            return new HostOutcome<RegisteredNativeAudioSourceRange>.Rejected("native-replica-audio-file-unavailable", Conflict: true);
        if (read.Offset < 0 || read.Offset >= file.File.Length || read.Offset % NativeReplicaMedia.RangeBytes != 0)
            return new HostOutcome<RegisteredNativeAudioSourceRange>.Rejected("invalid-native-replica-audio-range");
        var index = (int)(read.Offset / NativeReplicaMedia.RangeBytes);
        return new HostOutcome<RegisteredNativeAudioSourceRange>.Success(new(file.File, file.RangeDigests.AsSpan(index * 32, 32).ToArray(), file.Edited));
    }

    private HostOutcome<(string Digest, int Count)?> ReadRegisteredAudioPin(RegisteredNativeReplicaAudioRequest request,
        AuthenticatedHostInstance caller)
    {
        var authorized = RegisteredAudioAuthorization(request, caller);
        if (authorized is not HostOutcome<bool>.Success { Value: true })
            return ForwardBaselineOutcome<bool, (string Digest, int Count)?>(authorized);
        var baseline = request.Scope.Baseline;
        var operation = RegisteredAudioOperationId(request, caller.InstanceId);
        var key = OperationId(new HostOperationKey(caller.InstanceId, operation));
        var row = database.GetCollection<BsonDocument>("operation_receipts").FindById(key);
        if (row is null)
            return new HostOutcome<(string Digest, int Count)?>.Success(null);
        if (!GuidMatches(row["OriginInstanceId"], caller.InstanceId) || !GuidMatches(row["OperationId"], operation) ||
            !GuidMatches(row["LibraryId"], baseline.LibraryId) || !GuidMatches(row["AgreementId"], baseline.AgreementId) || !row["Receipt"].IsDocument)
            return new HostOutcome<(string Digest, int Count)?>.Rejected("native-replica-audio-receipt-conflict", Conflict: true);
        var receipt = row["Receipt"].AsDocument;
        if (!string.Equals(Text(receipt, "Type"), RegisteredNativeAudioReceipt, StringComparison.Ordinal) ||
            !receipt["Version"].IsInt32 || receipt["Version"].AsInt32 != 1 || !GuidMatches(receipt["SnapshotId"], baseline.OperationId) ||
            !GuidMatches(receipt["SourceInstanceId"], baseline.OriginInstanceId) || !GuidMatches(receipt["LocalCatalogId"], request.Scope.LocalCatalogId) ||
            !receipt["AgreementRevision"].IsInt64 || receipt["AgreementRevision"].AsInt64 != request.AgreementRevision ||
            !string.Equals(Text(receipt, "ScopeDigest"), request.ScopeDigest, StringComparison.Ordinal) ||
            !string.Equals(Text(receipt, "SourceManifestDigest"), request.Scope.SourceManifestDigest, StringComparison.Ordinal) ||
            !string.Equals(Text(receipt, "MetadataApprovalDigest"), request.Scope.MetadataApprovalDigest, StringComparison.Ordinal) ||
            Text(row, "IntentFingerprint") is not { } digest || !NativeReplicaMedia.IsDigest(digest) ||
            !receipt["FileCount"].IsInt32 || receipt["FileCount"].AsInt32 < 0)
            return new HostOutcome<(string Digest, int Count)?>.Rejected("native-replica-audio-receipt-conflict", Conflict: true);
        return new HostOutcome<(string Digest, int Count)?>.Success((digest, receipt["FileCount"].AsInt32));
    }

    private static RegisteredNativeAudioSourceFile? ReadRegisteredSourceFile(BsonDocument row, RegisteredNativeReplicaAudioRequest request)
    {
        if (!row["FileId"].IsGuid || !row["Length"].IsInt64 || row["Length"].AsInt64 <= 0 ||
            Text(row, "RelativePath") is not { } path || !NativeReplicaMedia.IsSafeRelativePath(path) ||
            Text(row, "Sha256") is not { } digest || !NativeReplicaMedia.IsDigest(digest) ||
            row["FileId"].AsGuid != NativeReplicaMedia.FileId(request.Scope, path) || !row["StableItemIds"].IsArray ||
            row["StableItemIds"].AsArray.Count == 0 || row["StableItemIds"].AsArray.Any(item => !item.IsGuid || item.AsGuid == Guid.Empty) ||
            !row["RangeDigests"].IsBinary || !RegisteredAudioRangesMatch(row["Length"].AsInt64, row["RangeDigests"].AsBinary))
            return null;
        var file = new NativeReplicaMediaFile(row["FileId"].AsGuid, path, row["Length"].AsInt64, digest,
            [.. row["StableItemIds"].AsArray.Select(item => item.AsGuid)]);
        if (row["EditedSource"].IsNull)
            return new(file, row["RangeDigests"].AsBinary);
        if (!row["EditedSource"].IsDocument || Text(row["EditedSource"].AsDocument, "Reference") is not { } json ||
            Text(row["EditedSource"].AsDocument, "FileIdentity") is not { Length: > 0 } identity ||
            ReadRegisteredNativeEditJson(json, RegisteredNativeEditMediaJson.Default.RegisteredNativeEditMediaReference) is not { } reference ||
            !RegisteredNativeEditMediaProtocol.IsReference(reference) || reference.Metadata.LibraryId != request.Scope.Baseline.LibraryId ||
            !file.StableItemIds.Contains(reference.StableItemId) || reference.Media.Length != file.Length ||
            !string.Equals(reference.Media.RelativePath, file.RelativePath, StringComparison.Ordinal) ||
            !string.Equals(reference.Media.Sha256, file.Sha256, StringComparison.Ordinal))
            return null;
        return new(file, row["RangeDigests"].AsBinary, new(reference, identity));
    }

    private static bool RegisteredAudioRangesMatch(long length, byte[] digests) => length > 0 && digests.Length % 32 == 0 &&
        digests.Length / 32 == 1 + (length - 1) / NativeReplicaMedia.RangeBytes;

    private static BsonDocument RegisteredAudioSourceScope(RegisteredNativeReplicaAudioRequest request, Guid receiver, string digest)
    {
        var key = request.Scope.Baseline;
        return new BsonDocument
        {
            ["LibraryId"] = key.LibraryId, ["AgreementId"] = key.AgreementId, ["SnapshotId"] = key.OperationId,
            ["RecipientInstanceId"] = receiver, ["ManifestDigest"] = digest
        };
    }

    private static BsonDocument RegisteredAudioSourceKey(BsonDocument owner, Guid fileId) => new() { ["Owner"] = owner, ["FileId"] = fileId };

    private static Guid RegisteredAudioOperationId(RegisteredNativeReplicaAudioRequest request, Guid receiver)
    {
        var key = request.Scope.Baseline;
        var identity = FormattableString.Invariant($"registered-native-audio-v1/{key.LibraryId:N}/{key.AgreementId:N}/{key.OperationId:N}/{receiver:N}");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16), bigEndian: true);
    }
}
