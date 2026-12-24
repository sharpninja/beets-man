using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.Persistence;

internal sealed partial class NativeMaintenanceEffects
{
    /// <inheritdoc />
    public async Task<Outcome<NativeMaintenanceResult>> ApplyAsync(NativeLibraryBinding binding, NativeMaintenanceReview review,
        Guid operationId, CancellationToken token)
    {
        try
        {
            var before = await reviews.ReadAsync(review.Scope, review.Version.ReviewId, token).ConfigureAwait(false);
            if (before is not Outcome<NativeMaintenanceReviewState?>.Success { Value: var state })
                return CopyFailure<NativeMaintenanceReviewState?, NativeMaintenanceResult>(before);
            if (state is null || state.AdmittedOperationId != operationId || state.Review.Version != review.Version)
                return Invalid<NativeMaintenanceResult>("native-maintenance-admission-missing");
            if (state.Completed is { } completed)
                return new Outcome<NativeMaintenanceResult>.Success(completed);

            if (state.Progress is null)
            {
                var checkedOwner = await ValidateEffectInputsAsync(binding, review, compareCatalog: !state.Staged, token).ConfigureAwait(false);
                if (checkedOwner is not Outcome<NativeMaintenanceStatus?>.Success { Value: var rejection })
                    return CopyFailure<NativeMaintenanceStatus?, NativeMaintenanceResult>(checkedOwner);
                if (rejection is { } status)
                    return new Outcome<NativeMaintenanceResult>.Success(NativeMaintenanceResult.WithoutEffects(status));

                var journaled = await SaveProgressAsync(review, operationId,
                    previous => previous ?? new(null, [.. review.Items.Select(item => new NativeMaintenanceFileProgress(item.Entity.StableId))]), token).ConfigureAwait(false);
                if (journaled is not Outcome<NativeMaintenanceProgress>.Success)
                    return CopyFailure<NativeMaintenanceProgress, NativeMaintenanceResult>(journaled);
            }

            if (review.Action is NativeMaintenanceAction.Move or NativeMaintenanceAction.Copy)
            {
                for (var index = 0; index < review.Items.Length; index++)
                {
                    var copied = await CopyAsync(binding, review, operationId, index, token).ConfigureAwait(false);
                    if (copied is not Outcome<bool>.Success { Value: true })
                        return CopyFailure<bool, NativeMaintenanceResult>(copied);
                }
            }

            if (review.Action != NativeMaintenanceAction.Copy)
            {
                var changed = await ApplyCatalogAsync(binding, review, operationId, token).ConfigureAwait(false);
                if (changed is not Outcome<bool>.Success { Value: true })
                    return CopyFailure<bool, NativeMaintenanceResult>(changed);
            }

            if (review.Action is NativeMaintenanceAction.Move or NativeMaintenanceAction.DeleteAudio)
            {
                for (var index = 0; index < review.Items.Length; index++)
                {
                    var deleted = await RemoveOriginalAsync(binding, review, operationId, index, token).ConfigureAwait(false);
                    if (deleted is not Outcome<bool>.Success { Value: true })
                        return CopyFailure<bool, NativeMaintenanceResult>(deleted);
                }
            }
            else if (review.Action == NativeMaintenanceAction.WriteCatalogTags)
            {
                for (var index = 0; index < review.Items.Length; index++)
                {
                    var written = await WriteTagsAsync(binding, review, operationId, index, token).ConfigureAwait(false);
                    if (written is not Outcome<bool>.Success { Value: true })
                        return CopyFailure<bool, NativeMaintenanceResult>(written);
                }
            }

            var proof = await VerifyAppliedFilesAsync(binding, review, operationId, token).ConfigureAwait(false);
            if (proof is not Outcome<bool>.Success { Value: true })
                return CopyFailure<bool, NativeMaintenanceResult>(proof);
            var catalogProof = await VerifyAppliedCatalogAsync(binding, review, operationId, token).ConfigureAwait(false);
            if (catalogProof is not Outcome<bool>.Success { Value: true })
                return CopyFailure<bool, NativeMaintenanceResult>(catalogProof);
            return new Outcome<NativeMaintenanceResult>.Success(new(NativeMaintenanceStatus.Applied,
                [.. review.Items.Select(item => item.Entity.StableId)],
                [.. review.Albums.Where(album => !album.Fields.IsDefaultOrEmpty).Select(album => album.StableId)]));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<NativeMaintenanceResult>.Cancelled();
        }
        catch (Exception error) when (IsFileError(error) || error is TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
        {
            logger.LogWarning(error, "Native maintenance operation {OperationId} requires independent media re-verification", operationId);
            return Pending<NativeMaintenanceResult>("native-maintenance-physical-effects-pending");
        }
    }

    private async Task<Outcome<bool>> ApplyCatalogAsync(NativeLibraryBinding binding, NativeMaintenanceReview review,
        Guid operationId, CancellationToken token)
    {
        var current = await ReadProgressAsync(review, operationId, token).ConfigureAwait(false);
        if (current is not Outcome<NativeMaintenanceProgress>.Success { Value: var progress })
            return CopyFailure<NativeMaintenanceProgress, bool>(current);
        if (progress.NativeResult is not null)
            return Done();

        var request = new NativeMaintenanceWorkerRequest(review.Scope, operationId,
            [.. review.Items.Select(item => item.Entity.Before.NativeKey)], review);
        var response = await InvokeAsync(binding, NativeWorkerOperation.ApplyMaintenance, request, token).ConfigureAwait(false);
        if (response is not { Status: NativeWorkerStatus.Success, Maintenance: { } result } ||
            result.OwningOperationId != operationId || result.ReviewDigest != review.Version.ReviewDigest)
            return Pending<bool>(response.Code ?? "native-maintenance-catalog-effect-pending");

        var saved = await SaveProgressAsync(review, operationId, previous => previous! with { NativeResult = result }, token).ConfigureAwait(false);
        return saved is Outcome<NativeMaintenanceProgress>.Success ? Done() : CopyFailure<NativeMaintenanceProgress, bool>(saved);
    }

    private async Task<Outcome<bool>> CopyAsync(NativeLibraryBinding binding, NativeMaintenanceReview review, Guid operationId,
        int position, CancellationToken token)
    {
        var item = review.Items[position];
        var pinned = item.Source!;
        var path = item.ProposedPath!;
        var existing = await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, path, token).ConfigureAwait(false);
        var read = await ReadProgressAsync(review, operationId, token).ConfigureAwait(false);
        if (read is not Outcome<NativeMaintenanceProgress>.Success { Value: var progress })
            return CopyFailure<NativeMaintenanceProgress, bool>(read);
        var fileState = progress.Files[position];
        if (existing is not null)
            return fileState.Destination == existing
                ? await RecordFileAsync(review, operationId, position, fileState with { DestinationVerified = true }, token).ConfigureAwait(false)
                : Pending<bool>("native-maintenance-late-destination-conflict");
        if (fileState.DestinationVerified)
            return Pending<bool>("native-maintenance-verified-destination-missing");

        using var local = DirectPeerAudioDestination.Open(binding.MusicRoot, pinned.RelativePath, createDirectories: false);
        using var source = local.OpenExisting();
        if (source is null || await NativeSelectiveTagFileOwner.MeasureAsync(source, pinned.RelativePath, token).ConfigureAwait(false) != pinned)
            return Pending<bool>("native-maintenance-source-file-changed");

        NativeMaintenanceMedia candidate;
        using (var target = DirectPeerAudioDestination.OpenProtectedMaintenanceCopy(binding.MusicRoot, path, Guid.NewGuid()))
        {
            source.Position = 0;
            await source.CopyToAsync(target.Content, token).ConfigureAwait(false);
            target.Content.Flush(flushToDisk: true);
            target.Content.Position = 0;
            var bytes = Convert.ToHexString(await SHA256.HashDataAsync(target.Content, token).ConfigureAwait(false));
            if (target.Content.Length != pinned.Length || bytes != pinned.Sha256 ||
                await NativeSelectiveTagFileOwner.MeasureAsync(source, pinned.RelativePath, token).ConfigureAwait(false) != pinned)
                return Pending<bool>("native-maintenance-source-file-changed");

            candidate = new NativeMaintenanceMedia(path, target.Content.Length, bytes, target.ReadIdentity());
            var saved = await RecordFileAsync(review, operationId, position, fileState with { Destination = candidate }, token).ConfigureAwait(false);
            if (saved is not Outcome<bool>.Success)
                return saved;
            token.ThrowIfCancellationRequested();
            if (!target.TryCommitNoReplace())
                return Pending<bool>("native-maintenance-late-destination-conflict");
        }
        var verification = await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, path, token).ConfigureAwait(false);
        return candidate == verification
            ? await RecordFileAsync(review, operationId, position, fileState with { Destination = candidate, DestinationVerified = true }, token).ConfigureAwait(false)
            : Pending<bool>("native-maintenance-owned-destination-unverified");
    }

    private async Task<Outcome<bool>> RemoveOriginalAsync(NativeLibraryBinding binding, NativeMaintenanceReview review, Guid operationId,
        int position, CancellationToken token)
    {
        var item = review.Items[position];
        var source = item.Source!;
        var read = await ReadProgressAsync(review, operationId, token).ConfigureAwait(false);
        if (read is not Outcome<NativeMaintenanceProgress>.Success { Value: var progress })
            return CopyFailure<NativeMaintenanceProgress, bool>(read);
        var fileState = progress.Files[position];
        if (fileState.SourceRemoved)
            return Done();
        if (progress.NativeResult is null)
            return Pending<bool>("native-maintenance-catalog-effect-pending");
        if (review.Action == NativeMaintenanceAction.Move &&
            await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, item.ProposedPath!, token).ConfigureAwait(false) != fileState.Destination)
            return Pending<bool>("native-maintenance-owned-destination-unverified");

        var removal = new NativeLocalAudioFileIntent(binding.LibraryId, binding.LocalCatalogId, ChildOperation(operationId, item.Entity.StableId),
            binding.MusicRoot, new(source.RelativePath, source.Length, source.Sha256, source.OwnerIdentity));
        var effect = await audio.DeleteAsync(removal, VerifyUnclaimedAsync, token).ConfigureAwait(false);
        return effect.Status == NativeLocalAudioDeletionStatus.Deleted
            ? await RecordFileAsync(review, operationId, position, fileState with { SourceRemoved = true }, token).ConfigureAwait(false)
            : Pending<bool>(effect.Code ?? "native-maintenance-removal-file-unverified");

        async Task<NativeLocalAudioClaimState> VerifyUnclaimedAsync(CancellationToken cancellation)
        {
            var response = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect,
                new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot)), cancellation).ConfigureAwait(false);
            if (response is not { Status: NativeWorkerStatus.Success, Inspection: { } inspection })
                return NativeLocalAudioClaimState.Unverified;
            return inspection.Items.Any(record => PathComparer.Equals(record.RelativeAudioPath, source.RelativePath))
                ? NativeLocalAudioClaimState.Claimed : NativeLocalAudioClaimState.Unclaimed;
        }
    }

    private async Task<Outcome<bool>> VerifyAppliedFilesAsync(NativeLibraryBinding binding, NativeMaintenanceReview review,
        Guid operationId, CancellationToken token)
    {
        var read = await ReadProgressAsync(review, operationId, token).ConfigureAwait(false);
        if (read is not Outcome<NativeMaintenanceProgress>.Success { Value: var progress })
            return CopyFailure<NativeMaintenanceProgress, bool>(read);
        for (var index = 0; index < review.Items.Length; index++)
        {
            var item = review.Items[index];
            var checkpoint = progress.Files[index];
            var sourcePath = item.Entity.Before.RelativeAudioPath;
            var actual = sourcePath is null ? null : await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, sourcePath, token).ConfigureAwait(false);
            var sourceValid = review.Action switch
            {
                NativeMaintenanceAction.Move or NativeMaintenanceAction.DeleteAudio => checkpoint.SourceRemoved && actual is null,
                NativeMaintenanceAction.WriteCatalogTags => checkpoint.DestinationVerified && actual == checkpoint.Destination,
                _ => actual == item.Source
            };
            if (!sourceValid)
                return Pending<bool>("native-maintenance-source-owner-reverification-required");
            if (review.Action is NativeMaintenanceAction.Move or NativeMaintenanceAction.Copy or NativeMaintenanceAction.Repoint)
            {
                var expected = review.Action == NativeMaintenanceAction.Repoint ? item.ObservedDestination : checkpoint.Destination;
                var observed = await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, item.ProposedPath!, token).ConfigureAwait(false);
                if (expected is null || observed != expected)
                    return Pending<bool>("native-maintenance-destination-owner-reverification-required");
            }
        }
        return Done();
    }

    private async Task<Outcome<bool>> VerifyAppliedCatalogAsync(NativeLibraryBinding binding, NativeMaintenanceReview review,
        Guid operationId, CancellationToken token)
    {
        var keys = review.Items.Select(item => item.Entity.Before.NativeKey).ToImmutableArray();
        if (review.Action == NativeMaintenanceAction.Copy)
        {
            var verified = await InvokeAsync(binding, NativeWorkerOperation.PreviewMaintenancePaths,
                new(review.Scope, Guid.Empty, keys), token).ConfigureAwait(false);
            return verified is { Status: NativeWorkerStatus.Success, Maintenance: { } observed } &&
                RecordsMatch(observed.Items, review.Items.Select(item => item.Entity.Before)) &&
                RecordsMatch(observed.Albums, review.Albums.Select(album => album.Before))
                ? Done() : Pending<bool>("native-maintenance-copy-catalog-owner-changed");
        }

        var read = await ReadProgressAsync(review, operationId, token).ConfigureAwait(false);
        if (read is not Outcome<NativeMaintenanceProgress>.Success { Value.NativeResult: { } recorded })
            return Pending<bool>("native-maintenance-catalog-effect-pending");
        if (review.Action is NativeMaintenanceAction.RemoveCatalog or NativeMaintenanceAction.DeleteAudio)
        {
            // The journal already retains the positively observed original stock removal. This read confirms those same keys still remain absent.
            var current = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect,
                new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot)), token).ConfigureAwait(false);
            return current is { Status: NativeWorkerStatus.Success, Inspection: { } inspection } &&
                recorded.RemovedItemKeys.SequenceEqual(keys) && !inspection.Items.Any(item => keys.Contains(item.NativeKey))
                ? Done() : Pending<bool>("native-maintenance-removal-readback-unverified");
        }

        var reopened = await InvokeAsync(binding, NativeWorkerOperation.ReadMaintenanceOutcome,
            new(review.Scope, operationId, keys, review), token).ConfigureAwait(false);
        return reopened is { Status: NativeWorkerStatus.Success, Maintenance: { } proof } &&
            proof.OwningOperationId == operationId && proof.ReviewDigest == recorded.ReviewDigest &&
            proof.CatalogEffects.Select(effect => effect.Approval.ApprovedIntentDigest)
                .SequenceEqual(recorded.CatalogEffects.Select(effect => effect.Approval.ApprovedIntentDigest))
            ? Done() : Pending<bool>("native-maintenance-catalog-readback-unverified");
    }

    private Task<Outcome<NativeMaintenanceProgress>> ReadProgressAsync(NativeMaintenanceReview review, Guid operationId,
        CancellationToken token) => reviews.UpdateAsync<NativeMaintenanceProgress>(review.Scope, review.Version.ReviewId, state =>
            state is { Progress: { } progress } && state.AdmittedOperationId == operationId
                ? new(new Outcome<NativeMaintenanceProgress>.Success(progress))
                : new(Pending<NativeMaintenanceProgress>("native-maintenance-admission-progress-lost")), token);

    private Task<Outcome<NativeMaintenanceProgress>> SaveProgressAsync(NativeMaintenanceReview review, Guid operationId,
        Func<NativeMaintenanceProgress?, NativeMaintenanceProgress> update, CancellationToken token) =>
        reviews.UpdateAsync<NativeMaintenanceProgress>(review.Scope, review.Version.ReviewId, state =>
        {
            if (state is null || state.AdmittedOperationId != operationId || state.Review.Version != review.Version)
                return new(Pending<NativeMaintenanceProgress>("native-maintenance-admission-progress-lost"));
            var next = update(state.Progress);
            return new(new Outcome<NativeMaintenanceProgress>.Success(next), state with { Progress = next });
        }, token);

    private async Task<Outcome<bool>> RecordFileAsync(NativeMaintenanceReview review, Guid operationId, int position,
        NativeMaintenanceFileProgress file, CancellationToken token)
    {
        var saved = await SaveProgressAsync(review, operationId,
            progress => progress! with { Files = progress!.Files.SetItem(position, file) }, token).ConfigureAwait(false);
        return saved is Outcome<NativeMaintenanceProgress>.Success ? Done() : CopyFailure<NativeMaintenanceProgress, bool>(saved);
    }

    private static Guid ChildOperation(Guid operationId, Guid itemId)
    {
        Span<byte> inputs = stackalloc byte[32];
        operationId.TryWriteBytes(inputs);
        itemId.TryWriteBytes(inputs[16..]);
        return new Guid(SHA256.HashData(inputs).AsSpan(0, 16));
    }

    private static Outcome<bool> Done() => new Outcome<bool>.Success(true);
    private static Outcome<T> Pending<T>(string code) => new Outcome<T>.DependencyFailure(code, true);
}
