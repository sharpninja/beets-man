using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.NativeManagement;

/// <summary>Runs the original scoped native management approvals in a sealed local batch.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and FR-LIBRARY-002#ac-batch-commit retain ordered private effects and readbacks.</remarks>
public sealed class NativeManagementBatchPublication(INativeImportBatchRunner imports, INativeTagEffectBatchRunner? tags = null,
    INativeMaintenanceBatchPublisher? maintenance = null)
    : INativeManagementBatchPublisher
{
    /// <inheritdoc />
    public async Task<Outcome<bool>> ValidateAsync(LibraryBatchScope scope, LibraryBatchReview review, CancellationToken token)
    {
        foreach (var entry in review.Entries.Where(entry => entry.Change.IsNativeManagement))
        {
            var context = Context(scope, entry.OperationId);
            var result = entry.Change switch
            {
                LibraryBatchChange.NativeImport import => await imports.ValidateAsync(import.Approved, context, token).ConfigureAwait(false),
                LibraryBatchChange.NativeTagEffect tag when tags is not null => await tags.ValidateAsync(tag.Review, context, token).ConfigureAwait(false),
                LibraryBatchChange.NativeMaintenance action when maintenance is not null =>
                    await ValidateMaintenanceAsync(scope, action, entry.OperationId, token).ConfigureAwait(false),
                _ => new Outcome<bool>.DependencyFailure("native-management-batch-owner-unavailable", true)
            };
            if (result is not Outcome<bool>.Success { Value: true })
                return result;
        }
        return new Outcome<bool>.Success(true);
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> PublishAsync(LibraryBatchScope scope, LibraryBatchReview review, CancellationToken token)
    {
        foreach (var entry in review.Entries.Where(entry => entry.Change.IsNativeManagement))
        {
            var context = Context(scope, entry.OperationId);
            var published = entry.Change switch
            {
                LibraryBatchChange.NativeImport import => await PublishImportAsync(import.Approved, context, token).ConfigureAwait(false),
                LibraryBatchChange.NativeTagEffect tag when tags is not null => await PublishTagAsync(tag.Review, context, token).ConfigureAwait(false),
                LibraryBatchChange.NativeMaintenance action when maintenance is not null =>
                    await PublishMaintenanceAsync(scope, action, entry.OperationId, token).ConfigureAwait(false),
                _ => new Outcome<bool>.DependencyFailure("native-management-batch-owner-unavailable", true)
            };
            if (published is not Outcome<bool>.Success { Value: true })
                return published;
        }
        return new Outcome<bool>.Success(true);
    }

    /// <summary>Preflights exact maintenance selection before entering the mixed batch.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove retain a changed collision or stale original without mutation.</remarks>
    private async Task<Outcome<bool>> ValidateMaintenanceAsync(LibraryBatchScope scope, LibraryBatchChange.NativeMaintenance action,
        Guid operation, CancellationToken token)
    {
        var validated = await maintenance!.ValidateAsync(scope, action, operation, token).ConfigureAwait(false);
        return validated is Outcome<NativeMaintenanceStatus?>.Success { Value: var status }
            ? status is null ? new Outcome<bool>.Success(true) : new Outcome<bool>.Conflict(MaintenanceFailure(status.Value), null)
            : LibraryBatchHandlers.CopyFailure<NativeMaintenanceStatus?, bool>(validated);
    }

    /// <summary>Reads the selected native and physical owner completion for the original staged operation.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove respects the exact original batch authorization and physical effects.</remarks>
    private async Task<Outcome<bool>> PublishMaintenanceAsync(LibraryBatchScope scope, LibraryBatchChange.NativeMaintenance action,
        Guid operation, CancellationToken token)
    {
        var published = await maintenance!.PublishAsync(scope, action, operation, token).ConfigureAwait(false);
        return published is Outcome<NativeMaintenanceResult>.Success { Value: var value }
            ? value is { Status: NativeMaintenanceStatus.Applied, LocalStage: null }
                ? new Outcome<bool>.Success(true)
                : new Outcome<bool>.DependencyFailure(MaintenanceFailure(value.Status), true)
            : LibraryBatchHandlers.CopyFailure<NativeMaintenanceResult, bool>(published);
    }

    /// <summary>Maps substantive maintenance precondition feedback to the owning review code.</summary>
    private static string MaintenanceFailure(NativeMaintenanceStatus status) => status switch
    {
        NativeMaintenanceStatus.Stale => "native-maintenance-review-stale",
        NativeMaintenanceStatus.CollisionChanged => "native-maintenance-collision-changed",
        NativeMaintenanceStatus.SeparateDeletionApprovalRequired => "native-maintenance-separate-approval-required",
        _ => "native-maintenance-batch-effect-unverified"
    };

    /// <summary>Reads back the exact approved import receipt under the staged operation.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and FR-LIBRARY-002#ac-batch-commit hold a failed or unverified active source under its original seal.</remarks>
    private async Task<Outcome<bool>> PublishImportAsync(NativeApprovedImportIntent intent, CommandContext context, CancellationToken token)
    {
        var receipt = await imports.ApplyAsync(intent, context, token).ConfigureAwait(false);
        if (receipt is not Outcome<NativeImportReceipt>.Success { Value: var completed })
            return LibraryBatchHandlers.CopyFailure<NativeImportReceipt, bool>(receipt);
        if (completed.OperationId != context.OperationId || completed.Approval != intent.Approval || completed.BatchStage is not null)
            return new Outcome<bool>.DependencyFailure("native-import-batch-receipt-mismatch", true);

        if (intent.Sources.IsDefaultOrEmpty || completed.Sources.IsDefaultOrEmpty ||
            completed.Sources.Any(row => row is not { Source: not null }) ||
            completed.Sources.Select(row => row.Source.Id).Distinct().Count() != completed.Sources.Length)
            return ImportReceiptMismatch();
        var approved = intent.Sources.Select(row => row.Source).ToArray();
        var selected = approved.Select(source => source.Id).ToHashSet();
        var active = completed.Sources.Where(row => selected.Contains(row.Source.Id)).ToArray();
        if (!active.Select(row => row.Source).SequenceEqual(approved))
            return ImportReceiptMismatch();

        // A retained receipt is immutable. Transient failures come from the owner's non-success outcome above.
        var unmet = active.FirstOrDefault(row => row.Disposition is NativeImportDisposition.Failed) ??
            active.FirstOrDefault(row => row.Disposition is NativeImportDisposition.Pending);
        if (unmet is not null)
            return new Outcome<bool>.DependencyFailure(string.IsNullOrWhiteSpace(unmet.Diagnostic)
                ? unmet.Disposition is NativeImportDisposition.Failed ? "native-import-batch-source-failed" : "native-import-batch-source-pending"
                : unmet.Diagnostic, false);

        return intent.Sources.Zip(active).All(pair => MatchesImportedSource(pair.First, pair.Second))
            ? new Outcome<bool>.Success(true) : ImportReceiptMismatch();
    }

    /// <summary>Checks the ordered members or verified no-effect decision in an approved active source.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag retains exact file identities, paths and byte pins for every accepted import member.</remarks>
    private static bool MatchesImportedSource(NativeImportSourceIntent source, NativeImportSourceResult result)
    {
        if (result.Files.IsDefault || result.Items.IsDefault)
            return false;
        if (result.Disposition is NativeImportDisposition.Skipped)
            return (source.Decision.Choice is ImportChoiceKind.Skip || source.Decision.Collision is NativeImportCollisionChoice.Skip)
                && result.Files.IsEmpty && result.Items.IsEmpty && result.Album is null;
        if (result.Disposition is NativeImportDisposition.Duplicate)
            return source.Plan?.Duplicate is { } retained && result.Files.IsEmpty &&
                result.Items.Select(ReadEntityIdentity).SequenceEqual(retained.Items.Select(ReadEntityIdentity)) &&
                ReadEntityIdentity(result.Album) == ReadEntityIdentity(retained.Album);
        if (source.Plan is not { Duplicate: null } plan || source.Members.IsDefaultOrEmpty || source.Members.Length != plan.Members.Length ||
            result.Files.Length != plan.Members.Length || result.Items.Length != plan.Members.Length)
            return false;
        var expected = plan.Collision?.Choice is NativeImportCollisionChoice.Replace ? NativeImportDisposition.Replaced :
            plan.Mode is NativeGuidedImportMode.Retag ? NativeImportDisposition.Retagged : NativeImportDisposition.Imported;
        if (result.Disposition != expected)
            return false;

        for (var index = 0; index < plan.Members.Length; index++)
        {
            var native = plan.Members[index];
            var input = source.Members[index];
            var published = result.Files[index];
            var item = result.Items[index];
            if (published is null || item is null || native.MemberId != input.MemberId || native.Ordinal != input.Ordinal ||
                native.MediaSize != input.MediaSize || !string.Equals(native.MediaSha256, input.MediaSha256, StringComparison.Ordinal) ||
                published.MemberId != input.MemberId ||
                !string.Equals(published.RelativePath, native.Proposed.RelativeAudioPath, StringComparison.Ordinal) ||
                !string.Equals(published.RelativePath, item.RelativeAudioPath, StringComparison.Ordinal) ||
                !string.Equals(published.Sha256, input.MediaSha256, StringComparison.Ordinal) || published.Size != input.MediaSize)
                return false;
        }
        return true;
    }

    private static (NativeEntityKind Kind, long NativeKey, string Digest)? ReadEntityIdentity(NativeEntityRecord? entity) =>
        entity is null ? null : (entity.Kind, entity.NativeKey, entity.IdentityDigest);

    private static Outcome<bool>.DependencyFailure ImportReceiptMismatch() => new("native-import-batch-receipt-mismatch", false);

    /// <summary>Verifies an applied tag direction after the selected owner reports its exact receipt.</summary>
    private async Task<Outcome<bool>> PublishTagAsync(NativeTagEffectReview review, CommandContext context, CancellationToken token)
    {
        var receipt = await tags!.ApplyAsync(review, context, token).ConfigureAwait(false);
        if (receipt is not Outcome<NativeTagEffectReceipt>.Success { Value: var completed })
            return LibraryBatchHandlers.CopyFailure<NativeTagEffectReceipt, bool>(receipt);
        return completed.OperationId == context.OperationId && completed.Review.ReviewId == review.ReviewId &&
            completed.Review.Revision == review.Revision && completed.Status == NativeTagEffectStatus.Applied
            ? new Outcome<bool>.Success(true)
            : new Outcome<bool>.DependencyFailure("native-tag-effect-batch-receipt-mismatch", true);
    }

    /// <summary>Replays the original child operation under the same selected local origin.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit preserves the original operation independently of the commit's transport request.</remarks>
    private static CommandContext Context(LibraryBatchScope scope, Guid operation) => new(
        new RequestContext(operation, scope.OriginInstanceId) { DirectCatalog = scope.NativeDirectCatalog }, operation);
}
