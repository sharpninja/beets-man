using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string NativeReplicaBindings = "native_replica_bindings";
    private const string DirectNativeBaselineCommand = "DirectNativeReplicaBaseline";

    /// <summary>Reads the exact approved replay receipt after rechecking the current Direct consent.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment refuses new reads or effects on an agreement after revocation.</remarks>
    internal Task<Outcome<DirectNativeBaselineReceipt?>> ReadDirectNativeBaselineReceiptAsync(DirectNativeBaselineAuthority authority,
        NativeApprovedReplicaBaseline approval, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<DirectNativeBaselineReceipt?>(repository => ReadNativeBaselineReceipt(repository, authority, approval), token), token);

    /// <summary>Commits the profile, native key map, consent binding, baseline checkpoints and receipt in one desktop transaction.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume publishes a verified native baseline and its metadata position together.</remarks>
    internal Task<Outcome<DirectNativeBaselineReceipt>> PublishDirectNativeBaselineAsync(DirectNativeBaselineAuthority authority,
        NativeApprovedReplicaBaseline approval, NativeReplicaBaselineManifest manifest, NativeReplicaBaselineReadback readback,
        string capabilityDigest, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeBaselineReceipt>(repository =>
        {
            var prior = ReadNativeBaselineReceipt(repository, authority, approval);
            if (prior is not Outcome<DirectNativeBaselineReceipt?>.Success { Value: var receipt })
                return NativeBaselineFailure<DirectNativeBaselineReceipt?, DirectNativeBaselineReceipt>(prior);
            if (receipt is not null)
                return new Outcome<DirectNativeBaselineReceipt>.Success(receipt);
            var intent = approval.Intent;
            if (!MatchesNativeBaseline(approval, readback) || !IsNativeDigest(capabilityDigest) ||
                !NativeReplicaBaselineProtocol.IsValid(manifest) ||
                !string.Equals(intent.SourceManifestDigest, NativeReplicaBaselineProtocol.Digest(manifest), StringComparison.Ordinal))
                return new Outcome<DirectNativeBaselineReceipt>.Invalid([new("native-replica-baseline-verification-invalid")]);

            var owner = new NativeLibraryBinding(authority.ProfileId, intent.Key.LibraryId, intent.LocalCatalogId,
                intent.Locations.ConfigurationPath, intent.Locations.CatalogPath, intent.Locations.MusicRoot, capabilityDigest, null, 0);
            var saved = SaveNativeBinding(owner, 0);
            if (saved is not Outcome<NativeLibraryBinding>.Success { Value: var binding })
                return NativeBaselineFailure<NativeLibraryBinding, DirectNativeBaselineReceipt>(saved);
            var ratings = manifest.ListenerRecords.Where(record => record.Change.Entity is ReplicaNativeTrackRating)
                .ToDictionary(record => record.Change.RecordId, record => ((ReplicaNativeTrackRating)record.Change.Entity!).Accepted);
            var observed = readback.Records.Select(record => new NativeEntityKeyUpdate(new(binding.LibraryId, record.Kind,
                record.StableEntityId, binding.LocalCatalogId, record.NativeKey,
                ratings.GetValueOrDefault(record.StableEntityId)?.AcceptedTrackRevision ?? 1, record.IdentityDigest), null)).ToImmutableArray();
            var mapped = SaveNativeMappings(binding.ProfileId, binding.Revision, observed, token);
            if (mapped is not Outcome<ImmutableArray<NativeEntityKey>>.Success)
                return NativeBaselineFailure<ImmutableArray<NativeEntityKey>, DirectNativeBaselineReceipt>(mapped);
            foreach (var (trackId, rating) in ratings)
                SaveAcceptedNativeTrackRating(binding.LibraryId, trackId, rating);
            foreach (var record in manifest.ListenerRecords.Where(record => record.Change.Kind != CatalogEntityKind.TrackRating))
            {
                token.ThrowIfCancellationRequested();
                if (!ApplyCatalogChange(binding.LibraryId, record.SourceRevision, record.Change))
                    return new Outcome<DirectNativeBaselineReceipt>.Conflict("native-replica-listener-record-conflict", null);
            }

            var key = intent.Key;
            var enrollments = database.GetCollection<BsonDocument>(NativeReplicaBindings);
            var enrollmentId = NativeReplicaEnrollmentId(key.LibraryId, key.AgreementId);
            if (enrollments.FindById(enrollmentId) is not null)
                return new Outcome<DirectNativeBaselineReceipt>.Conflict("native-replica-already-enrolled", null);
            enrollments.Insert(new BsonDocument
            {
                ["_id"] = enrollmentId, ["LocalCatalogId"] = binding.LocalCatalogId, ["PeerInstanceId"] = authority.Source.InstanceId,
                ["Transport"] = "Direct", ["ApprovedScopeDigest"] = authority.TermsDigest,
                ["ApprovalRevision"] = authority.AgreementRevision, ["State"] = "Active"
            });

            var checkpoints = database.GetCollection<BsonDocument>("direct_peer_checkpoints");
            if (!AddNativeBaselineCheckpoint(checkpoints, key, authority.Source.InstanceId, intent.StartingCheckpoint) ||
                !AddNativeBaselineCheckpoint(checkpoints, key, authority.Local.InstanceId, 0))
                return new Outcome<DirectNativeBaselineReceipt>.Conflict("native-replica-baseline-checkpoint-occupied", null);

            var result = new DirectNativeBaselineReceipt(key.LibraryId, key.AgreementId, binding.LocalCatalogId, key.OperationId, binding.ProfileId,
                intent.StartingCheckpoint, approval.ApprovedIntentDigest, readback.CatalogSha256);
            database.GetCollection<BsonDocument>("pending_operations").Insert(new BsonDocument
            {
                ["_id"] = NativeBaselineReceiptKey(authority, key), ["LibraryId"] = key.LibraryId,
                ["OriginInstanceId"] = authority.Local.InstanceId, ["OperationId"] = key.OperationId, ["DirectAgreementId"] = key.AgreementId,
                ["CommandType"] = DirectNativeBaselineCommand, ["State"] = "Accepted", ["IntentDigest"] = approval.ApprovedIntentDigest,
                ["NativeBaselineReceipt"] = AttachRetiredPlaylistReferences(new BsonDocument
                {
                    ["ProfileId"] = result.ProfileId, ["LocalCatalogId"] = result.LocalCatalogId,
                    ["StartingCheckpoint"] = result.StartingCheckpoint, ["CatalogSha256"] = result.CatalogSha256,
                    ["SourceManifestDigest"] = intent.SourceManifestDigest
                }, manifest, binding.LocalCatalogId, intent.SourceManifestDigest)
            });
            return new Outcome<DirectNativeBaselineReceipt>.Success(result);
        }, token), token);

    private Outcome<DirectNativeBaselineReceipt?> ReadNativeBaselineReceipt(DirectPeerAgreements repository, DirectNativeBaselineAuthority authority,
        NativeApprovedReplicaBaseline approval)
    {
        var intent = approval.Intent;
        var key = intent.Key;
        if (!DirectNativeAuthorityMatches(authority, approval, repository.Find(key.AgreementId)))
            return new Outcome<DirectNativeBaselineReceipt?>.Invalid([new("native-replica-baseline-authority-unavailable")]);
        var row = database.GetCollection<BsonDocument>("pending_operations").FindById(NativeBaselineReceiptKey(authority, key));
        if (row is null)
            return new Outcome<DirectNativeBaselineReceipt?>.Success(null);
        if (!string.Equals(row["CommandType"].AsString, DirectNativeBaselineCommand, StringComparison.Ordinal) ||
            !string.Equals(row["IntentDigest"].AsString, approval.ApprovedIntentDigest, StringComparison.Ordinal))
            return new Outcome<DirectNativeBaselineReceipt?>.Conflict("native-replica-baseline-operation-reused", null);
        var result = row["NativeBaselineReceipt"].AsDocument;
        if (result["LocalCatalogId"].AsGuid != intent.LocalCatalogId || result["ProfileId"].AsGuid != authority.ProfileId ||
            result["StartingCheckpoint"].AsInt64 != intent.StartingCheckpoint || !IsNativeDigest(result["CatalogSha256"].AsString) ||
            !result["SourceManifestDigest"].IsString ||
            !string.Equals(result["SourceManifestDigest"].AsString, intent.SourceManifestDigest, StringComparison.Ordinal))
            return new Outcome<DirectNativeBaselineReceipt?>.DependencyFailure("native-replica-baseline-receipt-invalid", false);
        return new Outcome<DirectNativeBaselineReceipt?>.Success(new(key.LibraryId, key.AgreementId, intent.LocalCatalogId, key.OperationId,
            authority.ProfileId, intent.StartingCheckpoint, approval.ApprovedIntentDigest, result["CatalogSha256"].AsString));
    }

    private static bool DirectNativeAuthorityMatches(DirectNativeBaselineAuthority authority, NativeApprovedReplicaBaseline approval,
        DirectPeerAgreementState? state)
    {
        var intent = approval.Intent;
        var key = intent.Key;
        return state is { Transcript.Terms.IsCompleteNativeReplica: true } && state.Revision == authority.AgreementRevision &&
            state.AllowsPeer(key.AgreementId, authority.Local, authority.Source, authority.TermsDigest) &&
            state.Transcript.Terms.LibraryId == key.LibraryId && state.Transcript.Terms.BaselineSourceId == key.OriginInstanceId &&
            key.OriginInstanceId == authority.Source.InstanceId && key.OperationId != Guid.Empty && authority.ProfileId != Guid.Empty &&
            intent.LocalCatalogId != Guid.Empty && intent.Version == 1 && intent.StartingCheckpoint >= 0 && intent.Records is not null &&
            Path.IsPathFullyQualified(authority.StagingRoot) && Path.IsPathFullyQualified(authority.ConfigurationPath) &&
            Path.IsPathFullyQualified(authority.MusicRoot) &&
            string.Equals(intent.StagingRoot, authority.StagingRoot, NativePathComparison) &&
            string.Equals(intent.Locations.ConfigurationPath, authority.ConfigurationPath, NativePathComparison) &&
            string.Equals(intent.Locations.MusicRoot, authority.MusicRoot, NativePathComparison) &&
            string.Equals(intent.Locations.CatalogPath, NativeReplicaProvisioning.CatalogPath(authority.StagingRoot, key,
                intent.LocalCatalogId), NativePathComparison) && IsNativeDigest(intent.SourceManifestDigest) &&
            string.Equals(approval.ApprovedIntentDigest, NativeReplicaProvisioning.ComputeDigest(intent), StringComparison.Ordinal);
    }

    private static bool MatchesNativeBaseline(NativeApprovedReplicaBaseline approval, NativeReplicaBaselineReadback readback)
    {
        var intent = approval.Intent;
        if (readback.LocalCatalogId != intent.LocalCatalogId || readback.Locations != intent.Locations ||
            readback.StartingCheckpoint != intent.StartingCheckpoint || !IsNativeDigest(readback.CatalogSha256) ||
            !string.Equals(readback.ApprovedIntentDigest, approval.ApprovedIntentDigest, StringComparison.Ordinal) ||
            readback.Records.Length != intent.Records.Length)
            return false;
        var expected = intent.Records.Select(entry => (entry.StableEntityId, entry.Record.Kind)).ToHashSet();
        return expected.Count == intent.Records.Length && readback.Records.All(row => row.NativeKey > 0 &&
            IsNativeDigest(row.IdentityDigest) && expected.Remove((row.StableEntityId, row.Kind))) && expected.Count == 0;
    }

    private static bool AddNativeBaselineCheckpoint(ILiteCollection<BsonDocument> checkpoints, NativeReplicaOperationKey scope, Guid origin, long position)
    {
        var id = $"{scope.AgreementId:N}:{origin:N}";
        if (checkpoints.FindById(id) is not null)
            return false;
        checkpoints.Insert(new BsonDocument
        {
            ["_id"] = id, ["AgreementId"] = scope.AgreementId, ["OriginInstanceId"] = origin,
            ["LibraryId"] = scope.LibraryId, ["ActiveSnapshotId"] = scope.OperationId, ["ThroughSequence"] = position, ["PeerAcknowledgedThrough"] = 0L
        });
        return true;
    }

    private static BsonDocument NativeReplicaEnrollmentId(Guid libraryId, Guid agreementId) =>
        new() { ["LibraryId"] = libraryId, ["AgreementId"] = agreementId };

    private static string NativeBaselineReceiptKey(DirectNativeBaselineAuthority authority, NativeReplicaOperationKey key) =>
        $"direct/{key.AgreementId:N}/{OperationId(new(authority.Local.InstanceId, key.OperationId))}";

    private static Outcome<TTo> NativeBaselineFailure<TFrom, TTo>(Outcome<TFrom> failure) => failure switch
    {
        Outcome<TFrom>.Invalid invalid => new Outcome<TTo>.Invalid(invalid.Issues),
        Outcome<TFrom>.Conflict conflict => new Outcome<TTo>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TFrom>.Cancelled => new Outcome<TTo>.Cancelled(),
        Outcome<TFrom>.DependencyFailure dependency => new Outcome<TTo>.DependencyFailure(dependency.Code, dependency.Retryable),
        _ => throw new InvalidOperationException("The native baseline operation did not report a failure.")
    };
}
