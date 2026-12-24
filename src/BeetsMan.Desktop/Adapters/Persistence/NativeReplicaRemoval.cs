using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Owns reviewed removal for a selected Direct or Registered local native replica.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review applies exact catalog tombstones and separately authorized audio effects.</remarks>
internal sealed class NativeReplicaRemoval(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker, NativeWorkspaceCatalog native,
    LiteDbCatalogReader reader, LibraryBatchScope scope, NativeLibraryBinding binding, Guid agreement, Guid snapshot,
    INativeLocalAudioFileOwner audio) : INativeReplicaRemoval
{
    private readonly INativeRemovalPersistence persistence = store;
    private readonly INativeEditOutbox outbox = store;

    public async Task<Outcome<NativeRemovalPreview>> PreviewAsync(GetRemovalPlan query, CancellationToken token)
    {
        var targets = await ReadTargetsAsync(query.TrackIds, query.CatalogRevision, token).ConfigureAwait(false);
        if (targets is not Outcome<ImmutableArray<NativeRemovalEntry>>.Success { Value: var current })
            return Failure<ImmutableArray<NativeRemovalEntry>, NativeRemovalPreview>(targets);
        var reviewed = ImmutableArray.CreateBuilder<NativeRemovalEntry>(current.Length);
        var paths = ImmutableArray.CreateBuilder<string>();
        foreach (var entry in current)
        {
            if (query.Mode == RemovalMode.CatalogOnly)
            {
                reviewed.Add(entry);
                continue;
            }
            if (entry.Before.RelativeAudioPath is not { Length: > 0 } path)
                return Invalid<NativeRemovalPreview>("native-removal-audio-path-unavailable");
            var inspected = await audio.InspectAsync(binding.MusicRoot, path, token).ConfigureAwait(false);
            if (inspected is not Outcome<NativeLocalAudioFingerprint>.Success { Value: var fingerprint })
                return Failure<NativeLocalAudioFingerprint, NativeRemovalPreview>(inspected);
            paths.Add(path);
            reviewed.Add(entry with { Audio = fingerprint });
        }

        var plan = new RemovalPlan(Guid.NewGuid(), query.LibraryId, query.CatalogRevision, query.Mode, query.TrackIds, paths.ToImmutable());
        var preview = new NativeRemovalPreview(plan, scope, agreement, snapshot, binding.LocalCatalogId, reviewed.MoveToImmutable());
        return preview.IsExact() ? await persistence.SavePreviewAsync(preview, token).ConfigureAwait(false) :
            Invalid<NativeRemovalPreview>("native-removal-preview-invalid");
    }

    public async Task<Outcome<NativeRemovalPreview>> ReadAsync(Guid planId, CancellationToken token)
    {
        var stored = await persistence.ReadPreviewAsync(scope, planId, token).ConfigureAwait(false);
        return stored switch
        {
            Outcome<NativeRemovalPreview?>.Success { Value: { } review } when Selected(review) => new Outcome<NativeRemovalPreview>.Success(review),
            Outcome<NativeRemovalPreview?>.Success => Invalid<NativeRemovalPreview>("library-maintenance-preview-required"),
            _ => Failure<NativeRemovalPreview?, NativeRemovalPreview>(stored)
        };
    }

    public async Task<Outcome<bool>> CheckAsync(NativeRemovalPreview preview, CancellationToken token)
    {
        if (!Selected(preview))
            return Invalid<bool>("native-removal-preview-scope-invalid");
        var targets = await ReadTargetsAsync(preview.Plan.TrackIds, preview.Plan.CatalogRevision, token).ConfigureAwait(false);
        if (targets is not Outcome<ImmutableArray<NativeRemovalEntry>>.Success { Value: var current })
            return Failure<ImmutableArray<NativeRemovalEntry>, bool>(targets);
        var observedEntries = current.ToBuilder();
        for (var index = 0; index < current.Length; index++)
        {
            if (preview.Entries[index].Audio is not { } approvedFile)
                continue;
            var observed = await audio.InspectAsync(binding.MusicRoot, approvedFile.RelativePath, token).ConfigureAwait(false);
            if (observed is not Outcome<NativeLocalAudioFingerprint>.Success { Value: var fingerprint })
                return Failure<NativeLocalAudioFingerprint, bool>(observed);
            if (fingerprint != approvedFile)
                return new Outcome<bool>.Conflict("native-audio-delete-reviewed-file-changed", null);
            observedEntries[index] = current[index] with { Audio = fingerprint };
        }
        var observedPreview = preview with { Entries = observedEntries.ToImmutable() };
        return preview.Matches(observedPreview, preview.Plan.PlanId) ? new Outcome<bool>.Success(true) :
            new Outcome<bool>.Conflict("native-removal-preview-stale", preview.Plan.CatalogRevision);
    }

    public async Task<Outcome<LibraryJobReceipt>> PublishAsync(NativeRemovalPreview preview, Guid operationId, CancellationToken token)
    {
        var prior = await persistence.ReadRemovalAsync(scope, operationId, token).ConfigureAwait(false);
        if (prior is not Outcome<NativeRemovalWork?>.Success { Value: var known })
            return Failure<NativeRemovalWork?, LibraryJobReceipt>(prior);
        if (known is null)
        {
            var verified = await CheckAsync(preview, token).ConfigureAwait(false);
            if (verified is not Outcome<bool>.Success { Value: true })
                return Failure<bool, LibraryJobReceipt>(verified);
        }
        var prepared = await persistence.PrepareRemovalAsync(preview, operationId, token).ConfigureAwait(false);
        if (prepared is not Outcome<NativeRemovalWork>.Success { Value: var work })
            return Failure<NativeRemovalWork, LibraryJobReceipt>(prepared);
        if (!work.Completed)
            await CompletePendingAsync(persistence, outbox, worker, audio, work, token).ConfigureAwait(false);
        return new Outcome<LibraryJobReceipt>.Success(new(operationId, preview.Plan.LibraryId, 1));
    }

    public async Task<Outcome<LibraryJobStatus>> ReadJobAsync(Guid jobId, CancellationToken token)
    {
        var stored = await persistence.ReadRemovalAsync(scope, jobId, token).ConfigureAwait(false);
        if (stored is not Outcome<NativeRemovalWork?>.Success { Value: var work })
            return Failure<NativeRemovalWork?, LibraryJobStatus>(stored);
        if (work is null || !Selected(work.Preview))
            return Invalid<LibraryJobStatus>("library-job-not-found");

        var revision = 1L + work.CatalogEffects.Count(effect => effect.AcceptedNativeRevision.HasValue) + work.VerifiedAudioTrackIds.Length;
        var phase = LibraryJobPhase.Running;
        if (work.Completed)
        {
            phase = LibraryJobPhase.Published;
            revision++;
        }
        else if (work.PendingCode is not null)
        {
            phase = LibraryJobPhase.ReviewRequired;
            revision++;
        }
        var catalogRevision = work.Completed
            ? work.CatalogEffects.Select(effect => effect.AcceptedNativeRevision).Max() : null;
        return new Outcome<LibraryJobStatus>.Success(new(jobId, work.Preview.Plan.LibraryId, revision, phase,
            CatalogRevision: catalogRevision, FailureCode: work.PendingCode, Retryable: !work.Completed && work.PendingCode is not null && work.Retryable));
    }

    private async Task<Outcome<ImmutableArray<NativeRemovalEntry>>> ReadTargetsAsync(ImmutableArray<Guid> ids, long revision, CancellationToken token)
    {
        var permitted = await store.CheckNativeReplicaTagEditAsync(scope, agreement, binding.LocalCatalogId, token).ConfigureAwait(false);
        if (permitted is not Outcome<bool>.Success { Value: true })
            return Failure<bool, ImmutableArray<NativeRemovalEntry>>(permitted);
        var working = await reader.ReadNativeRemovalInputAsync(binding, agreement, snapshot, scope, revision, token).ConfigureAwait(false);
        if (working is not Outcome<ImmutableArray<LibraryBatchEntry>>.Success { Value: var stages })
            return Failure<ImmutableArray<LibraryBatchEntry>, ImmutableArray<NativeRemovalEntry>>(working);
        var inspected = await native.ReadAsync(binding, token, allowNewMappings: false).ConfigureAwait(false);
        if (inspected is not Outcome<NativeWorkspaceRows>.Success { Value: var rows })
            return Failure<NativeWorkspaceRows, ImmutableArray<NativeRemovalEntry>>(inspected);

        var live = rows.NativeRecords.Where(row => row.Record.Kind == NativeEntityKind.Item).ToDictionary(row => row.StableEntityId);
        var pending = stages.SelectMany(stage => stage.NativeEffects()).Where(effect => effect.TargetKind == NativeEntityKind.Item)
            .ToLookup(effect => effect.StableEntityId);
        var legacyRemovals = stages.Select(stage => stage.Change).OfType<LibraryBatchChange.Remove>().Where(change => change.Native is null)
            .SelectMany(change => change.Plan.TrackIds).ToHashSet();
        var result = ImmutableArray.CreateBuilder<NativeRemovalEntry>(ids.Length);
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            if (!live.TryGetValue(id, out var item) || !rows.Tracks.TryGetValue(id, out var track) || legacyRemovals.Contains(id))
                return Invalid<ImmutableArray<NativeRemovalEntry>>("library-track-unavailable");
            var current = item.Record;
            var expected = track["SourceRevision"].AsInt64;
            foreach (var effect in pending[id])
            {
                if (effect.LocalCatalogId != binding.LocalCatalogId || effect.Key.AgreementId != agreement ||
                    effect.ExpectedNativeRevision != expected || effect.Accepted is not { } next || expected >= long.MaxValue - 1)
                    return new Outcome<ImmutableArray<NativeRemovalEntry>>.Conflict("native-removal-preview-stale", revision);
                current = next;
                expected++;
            }
            result.Add(new(id, expected, current, null));
        }
        return new Outcome<ImmutableArray<NativeRemovalEntry>>.Success(result.MoveToImmutable());
    }

    private bool Selected(NativeRemovalPreview preview) => preview.Scope == scope && preview.AgreementId == agreement &&
        preview.LocalCatalogId == binding.LocalCatalogId && preview.SnapshotId == snapshot && preview.IsExact();

    internal static async Task ResumePendingAsync(INativeRemovalPersistence persistence, INativeEditOutbox outbox,
        INativeLibraryWorker worker, INativeLocalAudioFileOwner audio, LibraryBatchScope scope, ILogger logger, CancellationToken token)
    {
        var pending = await persistence.ReadPendingRemovalsAsync(scope, token).ConfigureAwait(false);
        if (pending is not Outcome<ImmutableArray<NativeRemovalWork>>.Success { Value: var work })
            return;
        foreach (var item in work)
        {
            token.ThrowIfCancellationRequested();
            if (item.PendingCode is not null && !item.Retryable)
                continue;
            var result = await CompletePendingAsync(persistence, outbox, worker, audio, item, token).ConfigureAwait(false);
            if (result.PendingCode is { } code)
                logger.LogWarning("Native removal {OperationId} requires review ({Code}).", item.ParentOperationId, code);
        }
    }

    private static async Task<NativeRemovalWork> CompletePendingAsync(INativeRemovalPersistence repository, INativeEditOutbox outbox,
        INativeLibraryWorker worker, INativeLocalAudioFileOwner audio, NativeRemovalWork work, CancellationToken token)
    {
        var scope = work.Preview.Scope;
        var operation = work.ParentOperationId;
        for (var index = 0; index < work.CatalogEffects.Length; index++)
        {
            var entry = work.CatalogEffects[index];
            if (entry.AcceptedNativeRevision.HasValue)
                continue;
            var observed = await NativeLocalBatchPublisher.ReadOrApplyAsync(worker, entry, token).ConfigureAwait(false);
            if (observed is not Outcome<NativeApplyVerification>.Success { Value: var proof })
                return await HoldAsync(observed).ConfigureAwait(false);
            var accepted = await outbox.CompleteNativeEditAsync(entry.Key, proof, CancellationToken.None).ConfigureAwait(false);
            if (accepted is not Outcome<NativeEditOutboxEntry>.Success { Value: var confirmed })
                return await HoldAsync(accepted).ConfigureAwait(false);
            work = work with { CatalogEffects = work.CatalogEffects.SetItem(index, confirmed) };
        }

        for (var index = 0; index < work.Preview.Entries.Length; index++)
        {
            var entry = work.Preview.Entries[index];
            if (entry.Audio is not { } fingerprint || work.VerifiedAudioTrackIds.Contains(entry.TrackId))
                continue;
            var deleted = await ApplyReviewedAudioAsync(worker, audio, work.CatalogEffects[index], entry, token).ConfigureAwait(false);
            if (deleted.Status != NativeLocalAudioDeletionStatus.Deleted)
                return await HoldAsync(new Outcome<bool>.DependencyFailure(deleted.Code ?? "native-audio-delete-unavailable",
                    IsRetryableAudioDeletion(deleted))).ConfigureAwait(false);
            var recorded = await repository.RecordRemovalAudioAsync(scope, operation, entry.TrackId, fingerprint, CancellationToken.None).ConfigureAwait(false);
            if (recorded is not Outcome<NativeRemovalWork>.Success { Value: var updated })
                return await HoldAsync(recorded).ConfigureAwait(false);
            work = updated;
        }

        var finished = await repository.FinalizeRemovalAsync(scope, operation, token).ConfigureAwait(false);
        return finished is Outcome<NativeRemovalWork>.Success { Value: var completed } ? completed :
            await HoldAsync(finished).ConfigureAwait(false);

        async Task<NativeRemovalWork> HoldAsync<T>(Outcome<T> failure)
        {
            var (code, retryable) = failure switch
            {
                Outcome<T>.DependencyFailure dependency => (dependency.Code, dependency.Retryable),
                Outcome<T>.Conflict conflict => (conflict.Code, false),
                Outcome<T>.Invalid invalid when invalid.Issues.Count > 0 => (invalid.Issues[0].Code, false),
                Outcome<T>.Cancelled => ("native-removal-recovery-pending", true),
                _ => ("native-removal-proof-unavailable", false)
            };
            var saved = await repository.RecordRemovalIssueAsync(scope, operation, code, retryable, CancellationToken.None).ConfigureAwait(false);
            return saved is Outcome<NativeRemovalWork>.Success { Value: var state } ? state : work;
        }
    }

    internal static bool IsRetryableAudioDeletion(NativeLocalAudioDeletionResult result) =>
        result.Status == NativeLocalAudioDeletionStatus.Unavailable &&
        !string.Equals(result.Code, "native-audio-delete-filesystem-unsupported", StringComparison.Ordinal);

    internal static Task<NativeLocalAudioDeletionResult> ApplyReviewedAudioAsync(INativeLibraryWorker worker, INativeLocalAudioFileOwner audio,
        NativeEditOutboxEntry effect, NativeRemovalEntry target, CancellationToken token)
    {
        var approved = effect.Approval;
        if (target.Audio is not { } fingerprint || effect.AcceptedNativeRevision is not > 0 ||
            effect.Readback is not { WasRemoved: true, Record: null, OwningOperation: { } key } proof ||
            key != approved.Intent.Key || approved.Intent.StableEntityId != target.TrackId || approved.Intent.Accepted is not null ||
            approved.Intent.Before?.NativeKey != proof.NativeKey || proof.Kind != NativeEntityKind.Item ||
            !string.Equals(proof.OwningApprovalDigest, approved.ApprovedIntentDigest, StringComparison.Ordinal))
            return Task.FromResult(new NativeLocalAudioDeletionResult(NativeLocalAudioDeletionStatus.Changed, "native-audio-delete-catalog-proof-unavailable"));
        var intent = new NativeLocalAudioFileIntent(key.LibraryId, approved.Intent.LocalCatalogId, key.OperationId, effect.Locations.MusicRoot, fingerprint);
        return audio.DeleteAsync(intent, VerifyUnclaimedAsync, token);

        async Task<NativeLocalAudioClaimState> VerifyUnclaimedAsync(CancellationToken ct)
        {
            var live = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, effect.Locations), ct).ConfigureAwait(false);
            if (live is not { Status: NativeWorkerStatus.Success, Inspection: { Capabilities.ReadCatalog: true } inspection })
                return NativeLocalAudioClaimState.Unverified;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return inspection.Items.Any(item => item.NativeKey == proof.NativeKey ||
                string.Equals(item.RelativeAudioPath, fingerprint.RelativePath, comparison))
                ? NativeLocalAudioClaimState.Claimed : NativeLocalAudioClaimState.Unclaimed;
        }
    }

    private static Outcome<T> Invalid<T>(string code) => new Outcome<T>.Invalid([new(code)]);

    private static Outcome<T> Failure<TSource, T>(Outcome<TSource> source) =>
        LiteDbDesktopPlaylistStore.DirectCatalogFailure<TSource, T>(source);
}
