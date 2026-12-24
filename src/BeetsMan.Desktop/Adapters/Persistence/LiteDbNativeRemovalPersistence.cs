using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore : INativeRemovalPersistence
{
    private const string NativeRemovalPreviewCommand = "NativeRemovalPreview";
    private const string NativeRemovalCommand = "NativeRemoval";
    private const string NativeRemovalParentMarker = "NativeRemovalParentOperationId";

    /// <summary>Pins the complete reviewed selection without authorizing any file or metadata effect.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review captures exact local audio proof and binding without creating deliverable work.</remarks>
    public Task<Outcome<NativeRemovalPreview>> SavePreviewAsync(NativeRemovalPreview preview, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeRemovalPreview>(repository =>
        {
            if (!ValidNativeRemovalPreview(preview))
                return InvalidNativeOutbox<NativeRemovalPreview>("native-removal-preview-invalid");
            var owner = AuthorizeNativeRemoval(repository, preview, writable: true, token);
            if (owner is not Outcome<NativeLibraryBinding>.Success { Value: var binding })
                return NativeBaselineFailure<NativeLibraryBinding, NativeRemovalPreview>(owner);
            var pending = PendingRecords();
            var key = NativeRemovalPreviewKey(preview.Scope, preview.Plan.PlanId);
            if (pending.FindById(key) is { } prior)
            {
                var stored = ReadNativeRemovalEnvelope(prior, preview.Scope, preview.Plan.PlanId, isPreview: true);
                return stored is not null && NativeRemovalBindingMatches(stored.Payload, binding) && stored.Preview.Matches(preview, preview.Plan.PlanId)
                    ? new Outcome<NativeRemovalPreview>.Success(stored.Preview)
                    : NativeRemovalChanged<NativeRemovalPreview>("native-removal-preview-reused");
            }
            var prepared = WriteNativeRemovalEnvelope(key, preview, preview.Plan.PlanId, "Reviewed", NativeRemovalPreviewCommand, binding);
            pending.Insert(prepared);
            return new Outcome<NativeRemovalPreview>.Success(preview);
        }, token), token);

    /// <summary>Reads the exact saved local preview only from its original selected catalog and actor.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review refuses previews issued under changed roots, bindings, or snapshots.</remarks>
    public Task<Outcome<NativeRemovalPreview?>> ReadPreviewAsync(LibraryBatchScope scope, Guid planId, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeRemovalPreview?>(repository =>
        {
            if (!ValidRemovalOwnerScope(scope) || planId == Guid.Empty)
                return InvalidNativeOutbox<NativeRemovalPreview?>("native-removal-preview-invalid");
            var row = PendingRecords().FindById(NativeRemovalPreviewKey(scope, planId));
            if (row is null)
                return new Outcome<NativeRemovalPreview?>.Success(null);
            var stored = ReadNativeRemovalEnvelope(row, scope, planId, isPreview: true);
            if (stored is null)
                return NativeRemovalDamaged<NativeRemovalPreview?>();
            var authorized = AuthorizeNativeRemoval(repository, stored.Preview, writable: false, token);
            return authorized is Outcome<NativeLibraryBinding>.Success { Value: var binding }
                ? NativeRemovalBindingMatches(stored.Payload, binding) ? new Outcome<NativeRemovalPreview?>.Success(stored.Preview) :
                    NativeRemovalChanged<NativeRemovalPreview?>("native-removal-binding-changed")
                : NativeBaselineFailure<NativeLibraryBinding, NativeRemovalPreview?>(authorized);
        }, token), token);

    /// <summary>Consumes one exact approved preview and writes the ordered private outbox children in the same transaction.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review permits positive preview/mapping evidence only in a direct ordinary command.</remarks>
    public Task<Outcome<NativeRemovalWork>> PrepareRemovalAsync(NativeRemovalPreview preview, Guid operation, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeRemovalWork>(repository => PrepareNativeRemoval(repository, preview, operation, token), token), token);

    /// <summary>Checks all original before-values and their stable mapped revisions before committing any outbox reservation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review atomically consumes one saved preview under its ordinary command reservation.</remarks>
    private Outcome<NativeRemovalWork> PrepareNativeRemoval(DirectPeerAgreements repository, NativeRemovalPreview preview, Guid operation, CancellationToken token)
    {
        if (operation == Guid.Empty || !ValidNativeRemovalPreview(preview))
            return InvalidNativeOutbox<NativeRemovalWork>("native-removal-approval-invalid");
        var scope = preview.Scope;
        var current = ReadScopedNativeRemoval(repository, scope, operation, writable: true, token);
        if (current is not Outcome<NativeRemovalWork?>.Success { Value: var existing })
            return NativeBaselineFailure<NativeRemovalWork?, NativeRemovalWork>(current);
        if (existing is not null)
            return existing.Preview.Matches(preview, operation) ? new Outcome<NativeRemovalWork>.Success(existing) :
                NativeRemovalChanged<NativeRemovalWork>("native-removal-operation-reused");
        var authority = AuthorizeNativeRemoval(repository, preview, writable: true, token);
        if (authority is not Outcome<NativeLibraryBinding>.Success { Value: var binding })
            return NativeBaselineFailure<NativeLibraryBinding, NativeRemovalWork>(authority);
        if (!WithBatchRepository(batch => batch.IsDirect(scope, operation) && batch.Read(scope).BatchId is null &&
            batch.FindCommit(scope, operation) is null && batch.FindStage(scope, operation) is null))
            return NativeRemovalChanged<NativeRemovalWork>("native-removal-ordinary-approval-unavailable");
        var pending = PendingRecords();
        var previewRow = pending.FindById(NativeRemovalPreviewKey(scope, preview.Plan.PlanId));
        var savedPreview = previewRow is null ? null : ReadNativeRemovalEnvelope(previewRow, scope, preview.Plan.PlanId, isPreview: true);
        if (savedPreview is null || !RegisteredRevocationText(previewRow!, "State", "Reviewed") ||
            !NativeRemovalBindingMatches(savedPreview.Payload, binding) || !savedPreview.Preview.Matches(preview, operation))
            return NativeRemovalChanged<NativeRemovalWork>("native-removal-preview-stale");
        var outbox = database.GetCollection<BsonDocument>(NativeEditOutboxCollection);
        if (outbox.FindById(NativeOutboxId(new(scope.LibraryId, scope.OriginInstanceId, operation))) is not null ||
            pending.Exists(Query.And(Query.EQ("LibraryId", scope.LibraryId), Query.EQ("OriginInstanceId", scope.OriginInstanceId),
                Query.EQ("OperationId", operation))))
            return NativeRemovalChanged<NativeRemovalWork>("native-removal-operation-reused");

        var locations = RemovalLocations(binding);
        var entries = ImmutableArray.CreateBuilder<NativeEditOutboxEntry>(preview.Entries.Length);
        var seen = new HashSet<Guid>();
        foreach (var intent in preview.Effects(operation))
        {
            token.ThrowIfCancellationRequested();
            var key = new NativeEditOutboxKey(scope.LibraryId, scope.OriginInstanceId, intent.Key.OperationId);
            var approval = new NativeApprovedOperation(intent, NativeApprovalDigest.Compute(intent));
            if (key.OperationId == operation || !seen.Add(key.OperationId) || !NativeApplyJournalStorage.ValidApproval(approval) ||
                !NativeMetadataReplicaValues.IsCatalogOnlyIntent(intent) || outbox.FindById(NativeOutboxId(key)) is not null ||
                NativeOutboxLocations(intent) != locations || !MatchesDesktopNativeApplyOwner(intent))
                return NativeRemovalChanged<NativeRemovalWork>("native-removal-owner-revision-changed");
            var entry = new NativeEditOutboxEntry(key, Guid.Empty, preview.Plan.PlanId, operation, approval, locations, null, null);
            var document = WritePreparedNativeEdit(entry, preview.Plan.CatalogRevision, scope);
            document["Intent"].AsDocument[NativeRemovalParentMarker] = operation;
            outbox.Insert(document);
            entries.Add(entry);
        }
        if (entries.Count != preview.Entries.Length)
            return NativeRemovalChanged<NativeRemovalWork>("native-removal-preview-stale");

        var job = WriteNativeRemovalEnvelope(NativeRemovalJobKey(scope, operation), preview, operation, "Prepared", NativeRemovalCommand, binding);
        job["Payload"].AsDocument["VerifiedAudio"] = new BsonArray();
        pending.Insert(job);
        previewRow!["State"] = "Approved";
        previewRow["ApprovalOperationId"] = operation;
        return pending.Update(previewRow) ? new Outcome<NativeRemovalWork>.Success(new(preview, operation, entries.MoveToImmutable(), [], false)) :
            NativeRemovalDamaged<NativeRemovalWork>();
    }

    /// <summary>Reopens one ordinary operation with exact stored child approvals and optional physical proof.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation returns durable progress without reapplying or advancing any effect.</remarks>
    public Task<Outcome<NativeRemovalWork?>> ReadRemovalAsync(LibraryBatchScope scope, Guid operation, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeRemovalWork?>(repository => ReadScopedNativeRemoval(repository, scope, operation, writable: false, token), token), token);

    /// <summary>Reopens active Registered and Direct ordinary removal scopes from the current Desktop identities at restart.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation resumes only actual approved pending work under an exact active catalog.</remarks>
    internal Task<Outcome<ImmutableArray<LibraryBatchScope>>> ReadPendingRemovalScopesAsync(Guid library, Guid appOrigin, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<ImmutableArray<LibraryBatchScope>>(repository =>
        {
            if (library == Guid.Empty || appOrigin == Guid.Empty)
                return InvalidNativeOutbox<ImmutableArray<LibraryBatchScope>>("native-removal-job-scope-invalid");
            var identity = database.GetCollection<BsonDocument>("direct_peer_identity").FindById("device");
            var directOrigin = identity is null ? Guid.Empty : ReadDirectIdentity(identity).Identity.InstanceId;
            var origins = directOrigin != Guid.Empty && directOrigin != appOrigin ?
                Query.Or(Query.EQ("OriginInstanceId", appOrigin), Query.EQ("OriginInstanceId", directOrigin)) :
                Query.EQ("OriginInstanceId", appOrigin);
            var rows = PendingRecords().Find(Query.And(Query.EQ("CommandType", NativeRemovalCommand), Query.EQ("State", "Prepared"), origins));
            var scopes = new HashSet<LibraryBatchScope>();
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (!row["LibraryId"].IsGuid || !row["OperationId"].IsGuid || !row["OriginInstanceId"].IsGuid ||
                    !row["Payload"].IsDocument || !row["Payload"]["DirectPeer"].IsBoolean)
                    return NativeRemovalDamaged<ImmutableArray<LibraryBatchScope>>();
                var owner = row["OriginInstanceId"].AsGuid;
                var ownerLibrary = row["LibraryId"].AsGuid;
                var scope = new LibraryBatchScope(ownerLibrary, owner);
                if (row["Payload"]["DirectPeer"].AsBoolean)
                {
                    if (owner != directOrigin || directOrigin == Guid.Empty)
                        continue;
                    var ownership = row["Payload"]["Ownership"];
                    if (!ownership.IsDocument || !ownership["LocalCatalogId"].IsGuid || !row["AgreementId"].IsGuid)
                        return NativeRemovalDamaged<ImmutableArray<LibraryBatchScope>>();
                    scope = scope with { IsDirectPeer = true, NativeDirectCatalog = new(row["AgreementId"].AsGuid, ownership["LocalCatalogId"].AsGuid) };
                }
                else if (ownerLibrary != library || owner != appOrigin)
                {
                    continue;
                }
                var operation = row["OperationId"].AsGuid;
                var job = ReadNativeRemovalEnvelope(row, scope, operation, isPreview: false);
                if (operation == Guid.Empty || job is null)
                    return NativeRemovalDamaged<ImmutableArray<LibraryBatchScope>>();
                if (AuthorizeNativeRemoval(repository, job.Preview, writable: true, token) is not Outcome<NativeLibraryBinding>.Success { Value: var binding } ||
                    !NativeRemovalBindingMatches(job.Payload, binding))
                    continue;
                var current = ReadScopedNativeRemoval(repository, scope, operation, writable: true, token);
                if (current is not Outcome<NativeRemovalWork?>.Success { Value: not null })
                    return current is Outcome<NativeRemovalWork?>.Success ? NativeRemovalDamaged<ImmutableArray<LibraryBatchScope>>() :
                        NativeBaselineFailure<NativeRemovalWork?, ImmutableArray<LibraryBatchScope>>(current);
                scopes.Add(scope);
            }
            return new Outcome<ImmutableArray<LibraryBatchScope>>.Success([.. scopes.OrderBy(scope => scope.LibraryId)
                .ThenBy(scope => scope.NativeDirectCatalog?.AgreementId).ThenBy(scope => scope.OriginInstanceId)]);
        }, token), token);

    /// <summary>Lists only previously approved work in the exact current scoped catalog, even if batch mode was subsequently enabled.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation never resumes a private preview or crosses enrolled Desktop ownership.</remarks>
    public Task<Outcome<ImmutableArray<NativeRemovalWork>>> ReadPendingRemovalsAsync(LibraryBatchScope scope, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<ImmutableArray<NativeRemovalWork>>(repository =>
        {
            if (!ValidRemovalOwnerScope(scope))
                return InvalidNativeOutbox<ImmutableArray<NativeRemovalWork>>("native-removal-job-scope-invalid");
            var pending = PendingRecords().Find(Query.And(Query.EQ("LibraryId", scope.LibraryId), Query.EQ("OriginInstanceId", scope.OriginInstanceId),
                Query.EQ("CommandType", NativeRemovalCommand), Query.EQ("State", "Prepared"))).Where(row => MatchingNativeRemovalRoute(row, scope));
            var results = ImmutableArray.CreateBuilder<NativeRemovalWork>();
            foreach (var row in pending)
            {
                token.ThrowIfCancellationRequested();
                if (!row["OperationId"].IsGuid || row["OperationId"].AsGuid == Guid.Empty)
                    return NativeRemovalDamaged<ImmutableArray<NativeRemovalWork>>();
                var progress = ReadScopedNativeRemoval(repository, scope, row["OperationId"].AsGuid, writable: true, token);
                if (progress is not Outcome<NativeRemovalWork?>.Success { Value: { } work })
                    return progress is Outcome<NativeRemovalWork?>.Success ? NativeRemovalDamaged<ImmutableArray<NativeRemovalWork>>() :
                        NativeBaselineFailure<NativeRemovalWork?, ImmutableArray<NativeRemovalWork>>(progress);
                results.Add(work);
            }
            return new Outcome<ImmutableArray<NativeRemovalWork>>.Success(results.ToImmutable());
        }, token), token);

    /// <summary>Retains only exact positive file proof after all approved native removals have independently completed.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review prevents file-status claims from catalog-only intent or unapproved bytes.</remarks>
    public Task<Outcome<NativeRemovalWork>> RecordRemovalAudioAsync(LibraryBatchScope scope, Guid operation, Guid trackId,
        NativeLocalAudioFingerprint fingerprint, CancellationToken token) => WithPendingRemovalAsync(scope, operation, (work, row) =>
    {
        var expected = work.Preview.Entries.SingleOrDefault(entry => entry.TrackId == trackId)?.Audio;
        if (!work.MetadataCompleted || expected is null || expected != fingerprint)
            return NativeRemovalChanged<NativeRemovalWork>("native-removal-audio-proof-mismatch");
        if (work.VerifiedAudioTrackIds.Contains(trackId))
            return new Outcome<NativeRemovalWork>.Success(work);
        if (work.Completed)
            return NativeRemovalDamaged<NativeRemovalWork>();
        row["Payload"].AsDocument["VerifiedAudio"].AsArray.Add(WriteNativeRemovalAudioProof(trackId, fingerprint));
        ClearNativeRemovalIssue(row);
        return PendingRecords().Update(row) ? new Outcome<NativeRemovalWork>.Success(work with
        { VerifiedAudioTrackIds = work.VerifiedAudioTrackIds.Add(trackId), PendingCode = null, Retryable = true }) : NativeRemovalDamaged<NativeRemovalWork>();
    }, token);

    /// <summary>Records a recoverable or explicitly held incomplete owner result without claiming deletion.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains errors across restart independently of confirmed effects.</remarks>
    public Task<Outcome<NativeRemovalWork>> RecordRemovalIssueAsync(LibraryBatchScope scope, Guid operation, string code, bool retryable,
        CancellationToken token) => WithPendingRemovalAsync(scope, operation, (work, row) =>
    {
        if (!ValidNativeRemovalIssue(code))
            return InvalidNativeOutbox<NativeRemovalWork>("native-removal-issue-invalid");
        if (work.Completed)
            return new Outcome<NativeRemovalWork>.Success(work);
        var payload = row["Payload"].AsDocument;
        payload["PendingCode"] = code;
        payload["Retryable"] = retryable;
        return PendingRecords().Update(row) ? new Outcome<NativeRemovalWork>.Success(work with { PendingCode = code, Retryable = retryable }) :
            NativeRemovalDamaged<NativeRemovalWork>();
    }, token);

    /// <summary>Releases only the complete approved catalog effects and their proved local removal result in one transaction.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps local audio results private while assigning metadata-only delivery positions.</remarks>
    public Task<Outcome<NativeRemovalWork>> FinalizeRemovalAsync(LibraryBatchScope scope, Guid operation, CancellationToken token) =>
        WithPendingRemovalAsync(scope, operation, (work, row) => FinalizeNativeRemoval(work, row, token), token);

    /// <summary>Commits the complete parent state and assigns exact existing agreement positions together.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation never delivers a partial file or catalog outcome.</remarks>
    private Outcome<NativeRemovalWork> FinalizeNativeRemoval(NativeRemovalWork work, BsonDocument row, CancellationToken token)
    {
        if (work.Completed)
            return new Outcome<NativeRemovalWork>.Success(work);
        if (!work.MetadataCompleted || work.VerifiedAudioTrackIds.Length != work.Preview.Entries.Count(entry => entry.Audio is not null))
            return new Outcome<NativeRemovalWork>.DependencyFailure("native-removal-effects-incomplete", true);
        var scope = work.Preview.Scope;
        var outbox = database.GetCollection<BsonDocument>(NativeEditOutboxCollection);
        var positions = NativeDeliveryPositions(database, scope.LibraryId, scope.OriginInstanceId, token);
        foreach (var child in work.CatalogEffects)
        {
            token.ThrowIfCancellationRequested();
            var effect = outbox.FindById(NativeOutboxId(child.Key));
            if (effect is null || !RegisteredRevocationText(effect["DeliveryState"].AsDocument, "State", "Accepted"))
                return NativeRemovalDamaged<NativeRemovalWork>();
            var released = ReleaseNativeEdit(database, outbox, effect, child, positions);
            if (released is not Outcome<bool>.Success)
                return NativeBaselineFailure<bool, NativeRemovalWork>(released);
        }
        row["State"] = "Completed";
        ClearNativeRemovalIssue(row);
        return PendingRecords().Update(row) ? new Outcome<NativeRemovalWork>.Success(work with { Completed = true, PendingCode = null, Retryable = false }) :
            NativeRemovalDamaged<NativeRemovalWork>();
    }

    /// <summary>Reopens the exact writable owner within the transaction that updates its retained operation.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories reuses the Desktop owner lane for path proof and publication.</remarks>
    private Task<Outcome<NativeRemovalWork>> WithPendingRemovalAsync(LibraryBatchScope scope, Guid operation,
        Func<NativeRemovalWork, BsonDocument, Outcome<NativeRemovalWork>> update, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeRemovalWork>(repository =>
        {
            var current = ReadScopedNativeRemoval(repository, scope, operation, writable: true, token);
            if (current is not Outcome<NativeRemovalWork?>.Success { Value: var work })
                return NativeBaselineFailure<NativeRemovalWork?, NativeRemovalWork>(current);
            var row = PendingRecords().FindById(NativeRemovalJobKey(scope, operation));
            return work is not null && row is not null ? update(work, row) : InvalidNativeOutbox<NativeRemovalWork>("native-removal-job-unavailable");
        }, token), token);
}
