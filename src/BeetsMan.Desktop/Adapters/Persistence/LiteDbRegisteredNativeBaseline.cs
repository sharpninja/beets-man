using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Scopes one locally approved Registered Host baseline job independently of the remote source paths.</summary>
internal sealed record RegisteredNativeReplicaBaselineJob(NativeReplicaEnrollmentSnapshot Enrollment, Guid SnapshotId,
    Guid LocalCatalogId, Guid ReceivingRootId, string MusicRoot, RegisteredNativeReplicaBaselineReceipt? Receipt = null);

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RegisteredNativeBaselineCommand = "RegisteredNativeReplicaBaseline";

    /// <summary>Retains the exact locally approved root and catalog before receiving or provisioning the baseline.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-baseline-resume prevent a changed retry from replacing a different local catalog.</remarks>
    internal Task<Outcome<RegisteredNativeReplicaBaselineJob>> AdmitRegisteredNativeBaselineAsync(StartRegisteredNativeReplicaBaseline command,
        Guid snapshotId, CancellationToken token) => OnLaneAsync(() => Transact(() => AdmitRegisteredNativeBaseline(command, snapshotId), token), token);

    internal Task<Outcome<RegisteredNativeReplicaBaselineReceipt>> PublishRegisteredNativeBaselineAsync(RegisteredNativeReplicaBaselineJob job,
        NativeApprovedReplicaBaseline approval, NativeReplicaBaselineManifest manifest, NativeReplicaBaselineReadback readback,
        string capabilityDigest, CancellationToken token) =>
        OnLaneAsync(() => Transact(() => PublishRegisteredNativeBaseline(job, approval, manifest, readback, capabilityDigest, token), token), token);

    private Outcome<RegisteredNativeReplicaBaselineJob> AdmitRegisteredNativeBaseline(StartRegisteredNativeReplicaBaseline command, Guid snapshotId)
    {
        var reviewed = command.Reviewed;
        var terms = reviewed.Terms;
        if (!RegisteredNativeReplicaBaselineHandlers.IsAuthorized(reviewed, terms.LibraryId, terms.DesktopInstanceId) ||
            IsRegisteredNativeReplicaRevoked(terms.LibraryId, terms.AgreementId, terms.DesktopInstanceId) ||
            command.LocalCatalogId == Guid.Empty || command.ReceivingRootId == Guid.Empty || snapshotId == Guid.Empty)
            return new Outcome<RegisteredNativeReplicaBaselineJob>.Invalid([new("native-replica-baseline-authority-unavailable")]);
        if (AudioRoots().FindById(command.ReceivingRootId) is not { } receiving)
            return new Outcome<RegisteredNativeReplicaBaselineJob>.Invalid([new("native-replica-receiving-root-unapproved")]);
        var approved = ReadAudioRoot(receiving);
        var job = new RegisteredNativeReplicaBaselineJob(reviewed, snapshotId, command.LocalCatalogId, command.ReceivingRootId, approved.AbsolutePath);
        var operations = PendingRecords();
        var id = RegisteredBaselineOperationId(job);
        if (operations.FindById(id) is { } prior)
        {
            if (!RegisteredAdmissionMatches(prior, job))
                return new Outcome<RegisteredNativeReplicaBaselineJob>.Conflict("native-replica-baseline-operation-reused", null);
            if (!RegisteredRevocationText(prior, "State", "Accepted"))
                return RegisteredRevocationText(prior, "State", "Admitted")
                    ? new Outcome<RegisteredNativeReplicaBaselineJob>.Success(job)
                    : new Outcome<RegisteredNativeReplicaBaselineJob>.DependencyFailure("native-replica-baseline-receipt-invalid", false);
            return ReadRegisteredBaselineReceipt(prior, job) is { } receipt
                ? new Outcome<RegisteredNativeReplicaBaselineJob>.Success(job with { Receipt = receipt })
                : new Outcome<RegisteredNativeReplicaBaselineJob>.DependencyFailure("native-replica-baseline-receipt-invalid", false);
        }

        if (operations.Find(Query.EQ("LibraryId", terms.LibraryId)).Any(row => RegisteredRevocationText(row, "CommandType", RegisteredNativeBaselineCommand)
            && row["AgreementId"].IsGuid && row["AgreementId"].AsGuid == terms.AgreementId &&
            row["OriginInstanceId"].IsGuid && row["OriginInstanceId"].AsGuid == terms.DesktopInstanceId))
            return new Outcome<RegisteredNativeReplicaBaselineJob>.Conflict("native-replica-baseline-already-admitted", null);
        if (!IsNewRegisteredBaselineOwner(job))
            return new Outcome<RegisteredNativeReplicaBaselineJob>.Conflict("native-replica-baseline-owner-occupied", null);

        operations.Insert(new BsonDocument
        {
            ["_id"] = id, ["CommandType"] = RegisteredNativeBaselineCommand, ["State"] = "Admitted",
            ["LibraryId"] = terms.LibraryId, ["AgreementId"] = terms.AgreementId, ["OriginInstanceId"] = terms.DesktopInstanceId, ["OperationId"] = snapshotId,
            ["IntentDigest"] = reviewed.ScopeDigest, ["Payload"] = new BsonDocument
            {
                ["Version"] = 1, ["AgreementRevision"] = reviewed.AgreementRevision, ["SourceInstanceId"] = terms.OperatorInstanceId,
                ["LocalCatalogId"] = job.LocalCatalogId, ["ReceivingRootId"] = job.ReceivingRootId, ["MusicRoot"] = job.MusicRoot
            }
        });
        return new Outcome<RegisteredNativeReplicaBaselineJob>.Success(job);
    }

    /// <summary>Publishes the native profile, keys, listener state, grant, checkpoint and receipt together.</summary>
    private Outcome<RegisteredNativeReplicaBaselineReceipt> PublishRegisteredNativeBaseline(RegisteredNativeReplicaBaselineJob job,
        NativeApprovedReplicaBaseline approval, NativeReplicaBaselineManifest manifest, NativeReplicaBaselineReadback readback,
        string capabilityDigest, CancellationToken token)
    {
        var terms = job.Enrollment.Terms;
        if (IsRegisteredNativeReplicaRevoked(terms.LibraryId, terms.AgreementId, terms.DesktopInstanceId))
            return new Outcome<RegisteredNativeReplicaBaselineReceipt>.Invalid([new("native-replica-baseline-authority-revoked")]);
        var operations = PendingRecords();
        var admission = operations.FindById(RegisteredBaselineOperationId(job));
        if (admission is null || !RegisteredAdmissionMatches(admission, job))
            return new Outcome<RegisteredNativeReplicaBaselineReceipt>.Conflict("native-replica-baseline-admission-changed", null);
        if (RegisteredRevocationText(admission, "State", "Accepted"))
        {
            return ReadRegisteredBaselineReceipt(admission, job) is { } existing &&
                string.Equals(existing.ApprovalDigest, approval.ApprovedIntentDigest, StringComparison.Ordinal)
                ? new Outcome<RegisteredNativeReplicaBaselineReceipt>.Success(existing)
                : new Outcome<RegisteredNativeReplicaBaselineReceipt>.Conflict("native-replica-baseline-operation-reused", null);
        }
        if (!RegisteredRevocationText(admission, "State", "Admitted") || !IsNewRegisteredBaselineOwner(job) ||
            AudioRoots().FindById(job.ReceivingRootId) is not { } receiving ||
            !string.Equals(ReadAudioRoot(receiving).AbsolutePath, job.MusicRoot, NativePathComparison) ||
            !RegisteredBaselineReadbackMatches(job, approval, manifest, readback, capabilityDigest))
            return new Outcome<RegisteredNativeReplicaBaselineReceipt>.Invalid([new("native-replica-baseline-verification-invalid")]);

        var checkpoint = CatalogCheckpoint(terms.LibraryId);
        if (checkpoint is not null && (!checkpoint["OriginInstanceId"].IsGuid || checkpoint["OriginInstanceId"].AsGuid != terms.DesktopInstanceId ||
            !checkpoint["AppliedRevision"].IsInt64 || checkpoint["AppliedRevision"].AsInt64 > manifest.StartingCheckpoint))
            return new Outcome<RegisteredNativeReplicaBaselineReceipt>.Conflict("native-replica-baseline-checkpoint-changed", null);
        var stored = SaveRegisteredBaselineCatalog(job, approval, manifest, readback, capabilityDigest, token);
        if (stored is not Outcome<NativeLibraryBinding>.Success { Value: var binding })
            return NativeBaselineFailure<NativeLibraryBinding, RegisteredNativeReplicaBaselineReceipt>(stored);
        var enrollment = database.GetCollection<BsonDocument>(NativeReplicaBindings);
        enrollment.Insert(new BsonDocument
        {
            ["_id"] = NativeReplicaEnrollmentId(terms.LibraryId, terms.AgreementId), ["LocalCatalogId"] = binding.LocalCatalogId,
            ["PeerInstanceId"] = terms.OperatorInstanceId, ["Transport"] = nameof(NativeApplyRoute.RegisteredHost),
            ["ApprovedScopeDigest"] = job.Enrollment.ScopeDigest, ["ApprovalRevision"] = job.Enrollment.AgreementRevision, ["State"] = "Active"
        });
        var advanced = SaveReplicaCheckpoint(terms.LibraryId, terms.DesktopInstanceId, manifest.StartingCheckpoint,
            snapshotRequired: false, checkpoint, job.SnapshotId);
        if (advanced is not Outcome<ReplicationState>.Success)
            return NativeBaselineFailure<ReplicationState, RegisteredNativeReplicaBaselineReceipt>(advanced);

        admission["State"] = "Accepted";
        admission["BaselineReceipt"] = AttachRetiredPlaylistReferences(new BsonDocument
        {
            ["Version"] = 1, ["StartingCheckpoint"] = manifest.StartingCheckpoint, ["ManifestDigest"] = approval.Intent.SourceManifestDigest,
            ["ApprovalDigest"] = approval.ApprovedIntentDigest, ["CatalogSha256"] = readback.CatalogSha256
        }, manifest, binding.LocalCatalogId, approval.Intent.SourceManifestDigest);
        return operations.Update(admission) && operations.FindById(RegisteredBaselineOperationId(job)) is { } committed &&
            ReadRegisteredBaselineReceipt(committed, job) is { } receipt
            ? new Outcome<RegisteredNativeReplicaBaselineReceipt>.Success(receipt)
            : new Outcome<RegisteredNativeReplicaBaselineReceipt>.DependencyFailure("native-replica-baseline-receipt-invalid", true);
    }

    private Outcome<NativeLibraryBinding> SaveRegisteredBaselineCatalog(RegisteredNativeReplicaBaselineJob job, NativeApprovedReplicaBaseline approval,
        NativeReplicaBaselineManifest manifest, NativeReplicaBaselineReadback readback, string capabilityDigest, CancellationToken token)
    {
        var intent = approval.Intent;
        var owner = new NativeLibraryBinding(job.LocalCatalogId, intent.Key.LibraryId, job.LocalCatalogId,
            intent.Locations.ConfigurationPath, intent.Locations.CatalogPath, intent.Locations.MusicRoot, capabilityDigest, null, 0);
        var saved = SaveNativeBinding(owner, 0);
        if (saved is not Outcome<NativeLibraryBinding>.Success { Value: var binding })
            return saved;

        var ratings = manifest.ListenerRecords.Where(record => record.Change.Entity is ReplicaNativeTrackRating)
            .ToDictionary(record => record.Change.RecordId, record => ((ReplicaNativeTrackRating)record.Change.Entity!).Accepted);
        var keys = readback.Records.Select(row => new NativeEntityKeyUpdate(new(binding.LibraryId, row.Kind, row.StableEntityId,
            binding.LocalCatalogId, row.NativeKey, ratings.GetValueOrDefault(row.StableEntityId)?.AcceptedTrackRevision ?? 1, row.IdentityDigest),
            null)).ToImmutableArray();
        var mapped = SaveNativeMappings(binding.ProfileId, binding.Revision, keys, token);
        if (mapped is not Outcome<ImmutableArray<NativeEntityKey>>.Success)
            return NativeBaselineFailure<ImmutableArray<NativeEntityKey>, NativeLibraryBinding>(mapped);
        foreach (var (track, rating) in ratings)
            SaveAcceptedNativeTrackRating(binding.LibraryId, track, rating);
        foreach (var row in manifest.ListenerRecords.Where(record => record.Change.Kind != CatalogEntityKind.TrackRating))
        {
            token.ThrowIfCancellationRequested();
            if (!ApplyCatalogChange(binding.LibraryId, row.SourceRevision, row.Change))
                return new Outcome<NativeLibraryBinding>.Conflict("native-replica-listener-record-conflict", null);
        }
        return saved;
    }

    private bool IsNewRegisteredBaselineOwner(RegisteredNativeReplicaBaselineJob job)
    {
        var terms = job.Enrollment.Terms;
        var native = database.GetCollection<BsonDocument>(NativeLibraryBindings);
        return native.FindById(job.LocalCatalogId) is null && !native.Exists(Query.EQ("LibraryId", terms.LibraryId)) &&
            !native.Exists(Query.EQ("LocalCatalogId", job.LocalCatalogId)) &&
            !native.FindAll().Any(row => ReadNativeBinding(row) is { } binding && NativeBaselineRootsOverlap(job.MusicRoot, binding.MusicRoot)) &&
            database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(NativeReplicaEnrollmentId(terms.LibraryId, terms.AgreementId)) is null;
    }

    private static bool RegisteredAdmissionMatches(BsonDocument row, RegisteredNativeReplicaBaselineJob job)
    {
        var terms = job.Enrollment.Terms;
        if (!RegisteredRevocationText(row, "CommandType", RegisteredNativeBaselineCommand) || !RegisteredRevocationText(row, "IntentDigest", job.Enrollment.ScopeDigest)
            || !NativeBaselineGuid(row["LibraryId"], terms.LibraryId) || !NativeBaselineGuid(row["AgreementId"], terms.AgreementId) ||
            !NativeBaselineGuid(row["OriginInstanceId"], terms.DesktopInstanceId) || !NativeBaselineGuid(row["OperationId"], job.SnapshotId) ||
            !row["Payload"].IsDocument)
            return false;
        var payload = row["Payload"].AsDocument;
        return payload["Version"].IsInt32 && payload["Version"].AsInt32 == 1 && payload["AgreementRevision"].IsInt64 &&
            payload["AgreementRevision"].AsInt64 == job.Enrollment.AgreementRevision && NativeBaselineGuid(payload["SourceInstanceId"], terms.OperatorInstanceId) &&
            NativeBaselineGuid(payload["LocalCatalogId"], job.LocalCatalogId) && NativeBaselineGuid(payload["ReceivingRootId"], job.ReceivingRootId) &&
            payload["MusicRoot"].IsString && string.Equals(payload["MusicRoot"].AsString, job.MusicRoot, NativePathComparison);
    }

    private static RegisteredNativeReplicaBaselineReceipt? ReadRegisteredBaselineReceipt(BsonDocument row, RegisteredNativeReplicaBaselineJob job)
    {
        if (!row["BaselineReceipt"].IsDocument)
            return null;
        var receipt = row["BaselineReceipt"].AsDocument;
        if (!receipt["Version"].IsInt32 || receipt["Version"].AsInt32 != 1 || !receipt["StartingCheckpoint"].IsInt64 ||
            receipt["StartingCheckpoint"].AsInt64 < 0 || !receipt["ManifestDigest"].IsString || !IsNativeDigest(receipt["ManifestDigest"].AsString) ||
            !receipt["ApprovalDigest"].IsString || !IsNativeDigest(receipt["ApprovalDigest"].AsString) ||
            !receipt["CatalogSha256"].IsString || !IsNativeDigest(receipt["CatalogSha256"].AsString))
            return null;
        var terms = job.Enrollment.Terms;
        return new(terms.LibraryId, terms.AgreementId, job.SnapshotId, job.LocalCatalogId, job.LocalCatalogId,
            receipt["StartingCheckpoint"].AsInt64, receipt["ManifestDigest"].AsString, receipt["ApprovalDigest"].AsString, receipt["CatalogSha256"].AsString);
    }

    private static bool RegisteredBaselineReadbackMatches(RegisteredNativeReplicaBaselineJob job, NativeApprovedReplicaBaseline approval,
        NativeReplicaBaselineManifest manifest, NativeReplicaBaselineReadback readback, string capabilityDigest)
    {
        var terms = job.Enrollment.Terms;
        var intent = approval.Intent;
        var key = new NativeReplicaOperationKey(terms.LibraryId, terms.AgreementId, terms.OperatorInstanceId, job.SnapshotId);
        return NativeReplicaBaselineProtocol.IsValid(manifest) && intent.Version == 1 && manifest.Scope == key && intent.Key == key &&
            manifest.RecipientInstanceId == terms.DesktopInstanceId && manifest.AgreementRevision == job.Enrollment.AgreementRevision &&
            string.Equals(manifest.ApprovedScopeDigest, job.Enrollment.ScopeDigest, StringComparison.Ordinal) &&
            manifest.StartingCheckpoint == intent.StartingCheckpoint && intent.LocalCatalogId == job.LocalCatalogId &&
            string.Equals(intent.Locations.MusicRoot, job.MusicRoot, NativePathComparison) &&
            string.Equals(intent.Locations.ConfigurationPath, Path.Combine(intent.StagingRoot, "beets.yaml"), NativePathComparison) &&
            string.Equals(intent.Locations.CatalogPath, NativeReplicaProvisioning.CatalogPath(intent.StagingRoot, key, job.LocalCatalogId), NativePathComparison) &&
            string.Equals(intent.SourceManifestDigest, NativeReplicaBaselineProtocol.Digest(manifest), StringComparison.Ordinal) &&
            JsonSerializer.SerializeToUtf8Bytes(manifest.Records, NativeReplicaBaselineJson.Default.NativeReplicaBaselineEntryArray).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(intent.Records, NativeReplicaBaselineJson.Default.NativeReplicaBaselineEntryArray)) &&
            string.Equals(approval.ApprovedIntentDigest, NativeReplicaProvisioning.ComputeDigest(intent), StringComparison.Ordinal) &&
            IsNativeDigest(capabilityDigest) && MatchesNativeBaseline(approval, readback);
    }

    private static string RegisteredBaselineOperationId(RegisteredNativeReplicaBaselineJob job) =>
        OperationId(new(job.Enrollment.Terms.DesktopInstanceId, job.SnapshotId));

    private static bool NativeBaselineGuid(BsonValue observed, Guid expected) => observed.IsGuid && observed.AsGuid == expected;

    private static bool NativeBaselineRootsOverlap(string first, string second)
    {
        var one = Path.TrimEndingDirectorySeparator(first);
        var two = Path.TrimEndingDirectorySeparator(second);
        return string.Equals(one, two, NativePathComparison) ||
            one.StartsWith(Path.EndsInDirectorySeparator(two) ? two : two + Path.DirectorySeparatorChar, NativePathComparison) ||
            two.StartsWith(Path.EndsInDirectorySeparator(one) ? one : one + Path.DirectorySeparatorChar, NativePathComparison);
    }
}
