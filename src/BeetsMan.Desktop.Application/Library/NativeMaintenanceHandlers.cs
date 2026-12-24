using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using static BeetsMan.Desktop.Application.Library.LibraryBatchHandlers;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Resolves, admits, and runs exact native maintenance at the selected catalog and local batch boundary.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract and FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove.</remarks>
public sealed class NativeMaintenanceHandlers(INativeManagementOwnerResolver catalog, IRequestDispatcher selection,
    INativeMaintenanceReviewStore reviews, INativeMaintenanceEffectOwner effects, LibraryBatchHandlers batches)
    : ICommandHandler<OpenNativeMaintenanceReview, NativeMaintenanceReview>,
      IQueryHandler<GetNativeMaintenanceReview, NativeMaintenanceReview?>,
      ICommandHandler<ResolveNativeMaintenanceCollision, NativeMaintenanceReview>,
      ICommandHandler<CancelNativeMaintenanceReview, bool>,
      ICommandHandler<ApproveNativeAudioDeletion, NativeDeletionConsent?>,
      ICommandHandler<ConfirmNativeMaintenance, NativeMaintenanceResult>,
      ICommandHandler<ResumeNativeMaintenance, NativeMaintenanceResult>,
      INativeMaintenanceBatchPublisher
{
    /// <summary>Registers only the typed native maintenance workflows.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes
        .RegisterCommand<OpenNativeMaintenanceReview, NativeMaintenanceReview>(this)
        .RegisterQuery<GetNativeMaintenanceReview, NativeMaintenanceReview?>(this)
        .RegisterCommand<ResolveNativeMaintenanceCollision, NativeMaintenanceReview>(this)
        .RegisterCommand<CancelNativeMaintenanceReview, bool>(this)
        .RegisterCommand<ApproveNativeAudioDeletion, NativeDeletionConsent?>(this)
        .RegisterCommand<ConfirmNativeMaintenance, NativeMaintenanceResult>(this)
        .RegisterCommand<ResumeNativeMaintenance, NativeMaintenanceResult>(this);

    /// <inheritdoc />
    public Task<Outcome<NativeMaintenanceReview>> HandleAsync(OpenNativeMaintenanceReview command, CommandContext context,
        CancellationToken token) => WithCommandAsync(context, async (owner, ct) =>
    {
        if (!ValidOpen(command))
            return InvalidRequest<NativeMaintenanceReview>("native-maintenance-selection-invalid");

        var resolved = await selection.QueryAsync(command.Selection, context.Request, ct).ConfigureAwait(false);
        if (resolved is not Outcome<MusicGridSelection>.Success { Value: var rows })
            return CopyFailure<MusicGridSelection, NativeMaintenanceReview>(resolved);
        if (rows.ResultId != command.Selection.ResultId || rows.Rows.IsDefaultOrEmpty)
            return InvalidRequest<NativeMaintenanceReview>("native-maintenance-selection-mismatch");

        var observed = await effects.PreviewAsync(owner.Binding, owner.Scope, rows, command, ct).ConfigureAwait(false);
        if (observed is not Outcome<NativeMaintenanceReview>.Success { Value: var review })
            return observed;
        if (review.Scope != owner.Scope || review.Action != command.Action || review.Items.IsDefaultOrEmpty ||
            review.Albums.IsDefault || review.Collisions.IsDefault || review.EffectiveNamingRules.IsDefault)
            return InvalidRequest<NativeMaintenanceReview>("native-maintenance-preview-mismatch");

        var version = review.Version with { ReviewId = context.OperationId, Edition = 1, ReviewDigest = string.Empty };
        var normalized = command with { Repoint = command.Repoint.IsDefault ? [] : command.Repoint,
            FieldChanges = command.FieldChanges.IsDefault ? [] : command.FieldChanges };
        return await reviews.OpenAsync(new(Seal(review with { Version = version }), context.OperationId,
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalized, NativeMaintenancePrivateJson.Default.OpenNativeMaintenanceReview)))), ct).ConfigureAwait(false);
    }, token);

    /// <inheritdoc />
    public Task<Outcome<NativeMaintenanceReview?>> HandleAsync(GetNativeMaintenanceReview query, RequestContext context,
        CancellationToken token) => WithOwnerAsync<NativeMaintenanceReview?>(context, async (owner, ct) =>
    {
        if (query.ReviewId == Guid.Empty)
            return InvalidRequest<NativeMaintenanceReview?>("native-maintenance-review-id-invalid");

        var read = await reviews.ReadAsync(owner.Scope, query.ReviewId, ct).ConfigureAwait(false);
        return read is Outcome<NativeMaintenanceReviewState?>.Success { Value: var state }
            ? Accepted<NativeMaintenanceReview?>(state is { Cancelled: false, CollisionSuccessorId: null } ? state.Review : null)
            : CopyFailure<NativeMaintenanceReviewState?, NativeMaintenanceReview?>(read);
    }, token, writable: false);

    /// <inheritdoc />
    public Task<Outcome<NativeMaintenanceReview>> HandleAsync(ResolveNativeMaintenanceCollision command, CommandContext context,
        CancellationToken token) => WithCommandAsync(context, (owner, ct) =>
        reviews.UpdateAsync<NativeMaintenanceReview>(owner.Scope, command.Version.ReviewId, state =>
        {
            if (!Editable(state, command.Version) || !Enum.IsDefined(command.Decision))
                return new(ReviewChanged<NativeMaintenanceReview>("native-maintenance-collision-changed"));

            var review = state!.Review;
            var index = FindCollision(review.Collisions, command.ItemId);
            if (index < 0 || review.Collisions[index].Revision != command.ExpectedDecisionRevision)
                return new(ReviewChanged<NativeMaintenanceReview>("native-maintenance-collision-changed"));

            var decision = review.Collisions[index] with { Disposition = command.Decision, Revision = checked(command.ExpectedDecisionRevision + 1) };
            var version = review.Version with { ReviewId = context.OperationId, Edition = checked(review.Version.Edition + 1) };
            var successor = Seal(review with { Version = version, Collisions = review.Collisions.SetItem(index, decision) });
            return new(Accepted(successor), state with { CollisionSuccessorId = version.ReviewId }, new(successor, context.OperationId, state.OpenRequestDigest));
        }, ct), token);

    /// <inheritdoc />
    public Task<Outcome<bool>> HandleAsync(CancelNativeMaintenanceReview command, CommandContext context,
        CancellationToken token) => WithCommandAsync(context, (owner, ct) =>
        reviews.UpdateAsync<bool>(owner.Scope, command.Version.ReviewId, state =>
            Editable(state, command.Version)
                ? new(Accepted(true), state! with { Cancelled = true })
                : new(ReviewChanged<bool>("native-maintenance-review-stale")), ct), token);

    /// <inheritdoc />
    public Task<Outcome<NativeDeletionConsent?>> HandleAsync(ApproveNativeAudioDeletion command, CommandContext context,
        CancellationToken token) => WithCommandAsync(context, (owner, ct) =>
        reviews.UpdateAsync<NativeDeletionConsent?>(owner.Scope, command.Version.ReviewId, state =>
        {
            if (!Editable(state, command.Version) || state!.Review.Action != NativeMaintenanceAction.DeleteAudio ||
                state.Review.Items.Any(item => item.Source is null))
                return new(Accepted<NativeDeletionConsent?>(null));

            var review = state.Review;
            var consent = state.Consent ?? new(Guid.NewGuid(), owner.Scope, review.Version, [.. review.Items.Select(item =>
                new NativeDeletionTarget(item.Entity.StableId, item.Entity.Before.NativeKey, item.Entity.Revision, item.Source!))]);
            return new(Accepted<NativeDeletionConsent?>(consent), state with { Consent = consent });
        }, ct), token);

    /// <inheritdoc />
    public Task<Outcome<NativeMaintenanceResult>> HandleAsync(ConfirmNativeMaintenance command, CommandContext context,
        CancellationToken token) => WithCommandAsync(context, async (owner, ct) =>
    {
        var result = await batches.RouteMutationAsync<LibraryBatchChange.NativeMaintenance, NativeMaintenanceResult>(
            context, RunDirectAsync, PrepareStageAsync, MatchesStage, (_, stage) => new(NativeMaintenanceStatus.Staged, [], [], stage), ct,
            (stage, cancellation) => reviews.StageAsync(owner.Scope, command.Version.ReviewId,
                state => Admit(state, command, context.OperationId, staged: true), stage, cancellation)).ConfigureAwait(false);
        return SemanticFailure(result);

        async Task<Outcome<LibraryBatchChange.NativeMaintenance>> PrepareStageAsync(CancellationToken cancellation)
        {
            var ready = await ReadReadyAsync(owner, command, context.OperationId, allowStaged: false, cancellation).ConfigureAwait(false);
            return ready is Outcome<NativeMaintenanceReviewState>.Success { Value: var state }
                ? Accepted(new LibraryBatchChange.NativeMaintenance(state.Review, command.DeletionConsentId))
                : CopyFailure<NativeMaintenanceReviewState, LibraryBatchChange.NativeMaintenance>(ready);
        }

        async Task<Outcome<NativeMaintenanceResult>> RunDirectAsync(CancellationToken cancellation)
        {
            var ready = await ReadReadyAsync(owner, command, context.OperationId, allowStaged: false, cancellation).ConfigureAwait(false);
            if (ready is not Outcome<NativeMaintenanceReviewState>.Success { Value: var state })
                return CopyFailure<NativeMaintenanceReviewState, NativeMaintenanceResult>(ready);
            if (state.Completed is { } completed)
                return Accepted(completed);

            var admitted = await reviews.UpdateAsync<bool>(owner.Scope, command.Version.ReviewId,
                current => Admit(current, command, context.OperationId, staged: false), cancellation).ConfigureAwait(false);
            return admitted is Outcome<bool>.Success
                ? await ApplyAdmittedAsync(owner, state.Review, context.OperationId, cancellation).ConfigureAwait(false)
                : CopyFailure<bool, NativeMaintenanceResult>(admitted);
        }

        bool MatchesStage(LibraryBatchChange.NativeMaintenance staged) => staged.Review.Scope == owner.Scope &&
            staged.Review.Version == command.Version && staged.Review.Action == command.Action && staged.DeletionConsentId == command.DeletionConsentId &&
            CollisionChoicesMatch(staged.Review, command.CollisionChoices);
    }, token);

    /// <inheritdoc />
    public Task<Outcome<NativeMaintenanceResult>> HandleAsync(ResumeNativeMaintenance command, CommandContext context,
        CancellationToken token) => WithCommandAsync(context, async (owner, ct) =>
    {
        if (command.ReviewId == Guid.Empty)
            return InvalidRequest<NativeMaintenanceResult>("native-maintenance-review-id-invalid");

        var read = await reviews.ReadAsync(owner.Scope, command.ReviewId, ct).ConfigureAwait(false);
        if (read is not Outcome<NativeMaintenanceReviewState?>.Success { Value: var state })
            return CopyFailure<NativeMaintenanceReviewState?, NativeMaintenanceResult>(read);
        if (state is not { Cancelled: false, CollisionSuccessorId: null, AdmittedOperationId: { } operation })
            return Accepted(NativeMaintenanceResult.WithoutEffects(NativeMaintenanceStatus.Stale));
        if (state.Staged)
            return InvalidRequest<NativeMaintenanceResult>("native-maintenance-batch-resume-required");

        var reviewed = state.Review;
        var approval = new ConfirmNativeMaintenance(reviewed.Version, reviewed.Action, state.Consent?.ConsentId,
            [.. reviewed.Collisions.Select(choice => new NativeMaintenanceCollisionApproval(choice.ItemId, choice.Disposition, choice.Revision))]);
        return await HandleAsync(approval, context with { OperationId = operation }, ct).ConfigureAwait(false);
    }, token);

    /// <inheritdoc />
    public Task<Outcome<NativeMaintenanceStatus?>> ValidateAsync(LibraryBatchScope scope, LibraryBatchChange.NativeMaintenance change,
        Guid entryOperationId, CancellationToken token) =>
        WithStagedOwnerAsync<NativeMaintenanceStatus?>(scope, change, entryOperationId, (owner, state, ct) =>
            state.Completed is not null || state.Progress is not null ? Task.FromResult(Accepted<NativeMaintenanceStatus?>(null)) :
                effects.ValidateAsync(owner.Binding, state.Review, ct), token);

    /// <inheritdoc />
    public Task<Outcome<NativeMaintenanceResult>> PublishAsync(LibraryBatchScope scope, LibraryBatchChange.NativeMaintenance change,
        Guid entryOperationId, CancellationToken token) =>
        WithStagedOwnerAsync<NativeMaintenanceResult>(scope, change, entryOperationId, (owner, state, ct) =>
            state.Completed is { } completed ? Task.FromResult(Accepted(completed)) :
                ApplyAdmittedAsync(owner, state.Review, entryOperationId, ct), token);

    private async Task<Outcome<TResult>> WithStagedOwnerAsync<TResult>(LibraryBatchScope scope, LibraryBatchChange.NativeMaintenance change,
        Guid operationId, Func<ResolvedOwner, NativeMaintenanceReviewState, CancellationToken, Task<Outcome<TResult>>> run, CancellationToken token)
    {
        if (scope.LibraryId != change.Review.Scope.LibraryId || scope.OriginInstanceId != change.Review.Scope.OriginInstanceId ||
            scope.NativeDirectCatalog is { } direct && direct.AgreementId != change.Review.Scope.AgreementId)
            return InvalidRequest<TResult>("native-maintenance-batch-scope-mismatch");

        return await WithOwnerAsync<TResult>(new(Guid.NewGuid(), scope.OriginInstanceId) { DirectCatalog = scope.NativeDirectCatalog }, async (owner, ct) =>
        {
            var read = await reviews.ReadAsync(owner.Scope, change.Review.Version.ReviewId, ct).ConfigureAwait(false);
            if (read is not Outcome<NativeMaintenanceReviewState?>.Success { Value: var state })
                return CopyFailure<NativeMaintenanceReviewState?, TResult>(read);
            var command = new ConfirmNativeMaintenance(change.Review.Version, change.Review.Action, change.DeletionConsentId,
                [.. change.Review.Collisions.Select(collision => new NativeMaintenanceCollisionApproval(collision.ItemId, collision.Disposition, collision.Revision))]);
            if (state is not { Staged: true } || state.AdmittedOperationId != operationId || Reject(state, command, operationId) is not null)
                return InvalidRequest<TResult>("native-maintenance-batch-approval-mismatch");
            return await run(owner, state, ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    private async Task<Outcome<NativeMaintenanceReviewState>> ReadReadyAsync(ResolvedOwner owner, ConfirmNativeMaintenance command,
        Guid operationId, bool allowStaged, CancellationToken token)
    {
        var read = await reviews.ReadAsync(owner.Scope, command.Version.ReviewId, token).ConfigureAwait(false);
        if (read is not Outcome<NativeMaintenanceReviewState?>.Success { Value: var state })
            return CopyFailure<NativeMaintenanceReviewState?, NativeMaintenanceReviewState>(read);
        if (Reject(state, command, operationId) is { } status)
            return RejectOutcome<NativeMaintenanceReviewState>(status);
        if (state!.Staged && !allowStaged)
            return RejectOutcome<NativeMaintenanceReviewState>(NativeMaintenanceStatus.Stale);
        if (state.AdmittedOperationId == operationId)
            return Accepted(state);
        var validation = await effects.ValidateAsync(owner.Binding, state.Review, token).ConfigureAwait(false);
        return validation is not Outcome<NativeMaintenanceStatus?>.Success { Value: var verdict }
            ? CopyFailure<NativeMaintenanceStatus?, NativeMaintenanceReviewState>(validation)
            : verdict is { } rejection ? RejectOutcome<NativeMaintenanceReviewState>(rejection) : Accepted(state);
    }

    private async Task<Outcome<NativeMaintenanceResult>> ApplyAdmittedAsync(ResolvedOwner owner, NativeMaintenanceReview review,
        Guid operationId, CancellationToken token)
    {
        var applied = await effects.ApplyAsync(owner.Binding, review, operationId, token).ConfigureAwait(false);
        if (applied is not Outcome<NativeMaintenanceResult>.Success { Value: var result })
            return applied;
        if (result.Status == NativeMaintenanceStatus.Applied &&
            (!result.VerifiedItems.SequenceEqual(review.Items.Select(item => item.Entity.StableId)) ||
             !result.VerifiedAlbums.SequenceEqual(AffectedAlbums(review))))
            return InvalidRequest<NativeMaintenanceResult>("native-maintenance-readback-mismatch");

        return await reviews.UpdateAsync<NativeMaintenanceResult>(owner.Scope, review.Version.ReviewId, state =>
            state is null || state.AdmittedOperationId != operationId
                ? new(ReviewChanged<NativeMaintenanceResult>("native-maintenance-admission-lost"))
                : state.Completed is { } settled ? new(Accepted(settled))
                : state.Staged && state.Progress is null && result.Status != NativeMaintenanceStatus.Applied ? new(Accepted(result))
                : new(Accepted(result), state with { Completed = result }), token).ConfigureAwait(false);
    }

    private Task<Outcome<TResult>> WithCommandAsync<TResult>(CommandContext context,
        Func<ResolvedOwner, CancellationToken, Task<Outcome<TResult>>> run, CancellationToken token) =>
        context.OperationId == Guid.Empty ? Task.FromResult(InvalidRequest<TResult>("native-maintenance-operation-id-invalid")) :
            WithOwnerAsync(context.Request, run, token);

    private async Task<Outcome<TResult>> WithOwnerAsync<TResult>(RequestContext context,
        Func<ResolvedOwner, CancellationToken, Task<Outcome<TResult>>> run, CancellationToken token, bool writable = true)
    {
        if (context.CorrelationId == Guid.Empty || context.OriginInstanceId is not { } origin || origin == Guid.Empty)
            return InvalidRequest<TResult>("native-maintenance-origin-invalid");
        var resolved = await catalog.ResolveAsync(context, writable, token).ConfigureAwait(false);
        if (resolved is not Outcome<NativeManagementCatalogOwner>.Success { Value: var owner })
            return CopyFailure<NativeManagementCatalogOwner, TResult>(resolved);
        var binding = owner.Binding;
        if (origin != owner.OriginInstanceId || binding.LibraryId == Guid.Empty || binding.LocalCatalogId == Guid.Empty || binding.ProfileId == Guid.Empty ||
            context.DirectCatalog is { } direct && binding.LocalCatalogId != direct.LocalCatalogId)
            return InvalidRequest<TResult>("native-maintenance-scope-invalid");
        var scope = new NativeMaintenanceScope(binding.LibraryId, binding.LocalCatalogId, origin, binding.ProfileId, binding.Revision,
            owner.AgreementId, owner.SnapshotId);
        return await run(new(binding, scope), token).ConfigureAwait(false);
    }

    private static NativeMaintenanceReviewUpdate<bool> Admit(NativeMaintenanceReviewState? state, ConfirmNativeMaintenance command,
        Guid operationId, bool staged)
    {
        if (Reject(state, command, operationId) is { } rejection)
            return new(RejectOutcome<bool>(rejection));
        if (state!.AdmittedOperationId == operationId && state.Staged != staged)
            return new(RejectOutcome<bool>(NativeMaintenanceStatus.Stale));
        return new(Accepted(true), state with { AdmittedOperationId = operationId, Staged = staged });
    }

    private static NativeMaintenanceStatus? Reject(NativeMaintenanceReviewState? state, ConfirmNativeMaintenance command, Guid operationId)
    {
        if (state?.CollisionSuccessorId is not null)
            return NativeMaintenanceStatus.CollisionChanged;
        if (state is null || state.Cancelled || state.Review.Version != command.Version ||
            state.AdmittedOperationId is { } approved && approved != operationId)
            return NativeMaintenanceStatus.Stale;
        if (state.Review.Action == NativeMaintenanceAction.DeleteAudio &&
            (state.Consent is null || state.Consent.ConsentId != command.DeletionConsentId || command.Action != state.Review.Action))
            return NativeMaintenanceStatus.SeparateDeletionApprovalRequired;
        if (state.Review.Action != command.Action || command.Action != NativeMaintenanceAction.DeleteAudio && command.DeletionConsentId is not null)
            return NativeMaintenanceStatus.Stale;
        return !CollisionChoicesMatch(state.Review, command.CollisionChoices) ||
            state.Review.Collisions.Any(collision => collision.Disposition == NativeMaintenanceDisposition.Unresolved)
            ? NativeMaintenanceStatus.CollisionChanged : null;
    }

    private static bool CollisionChoicesMatch(NativeMaintenanceReview review, ImmutableArray<NativeMaintenanceCollisionApproval> choices) =>
        review.Collisions.IsEmpty ? choices.IsDefaultOrEmpty : !choices.IsDefault &&
        choices.SequenceEqual(review.Collisions.Select(collision => new NativeMaintenanceCollisionApproval(collision.ItemId,
            collision.Disposition, collision.Revision)));

    private static bool Editable(NativeMaintenanceReviewState? state, NativeMaintenanceReviewVersion version) =>
        state is { Cancelled: false, CollisionSuccessorId: null, AdmittedOperationId: null } && state.Review.Version == version;

    private static bool ValidOpen(OpenNativeMaintenanceReview command) =>
        Enum.IsDefined(command.Action) && command.Selection.ResultId != Guid.Empty && command.Selection.SurfaceId != Guid.Empty &&
        (command.Action == NativeMaintenanceAction.WriteCatalogTags ? !command.FieldChanges.IsDefaultOrEmpty : command.FieldChanges.IsDefaultOrEmpty) &&
        (command.Action == NativeMaintenanceAction.Repoint ? !command.Repoint.IsDefaultOrEmpty : command.Repoint.IsDefaultOrEmpty);

    private static int FindCollision(ImmutableArray<NativeMaintenanceCollision> collisions, Guid itemId)
    {
        for (var index = 0; index < collisions.Length; index++)
            if (collisions[index].ItemId == itemId)
                return index;
        return -1;
    }

    private static IEnumerable<Guid> AffectedAlbums(NativeMaintenanceReview review) =>
        review.Action == NativeMaintenanceAction.WriteCatalogTags
            ? review.Albums.Where(album => !album.Fields.IsDefaultOrEmpty).Select(album => album.StableId) : [];

    private static NativeMaintenanceReview Seal(NativeMaintenanceReview review) =>
        review with { Version = review.Version with { ReviewDigest = review.ComputeDigest() } };

    private static Outcome<T> Accepted<T>(T value) => new Outcome<T>.Success(value);
    private static Outcome<T> InvalidRequest<T>(string code) => new Outcome<T>.Invalid([new(code)]);
    private static Outcome<T> ReviewChanged<T>(string code) => new Outcome<T>.Conflict(code, null);
    private static Outcome<T> RejectOutcome<T>(NativeMaintenanceStatus status) => InvalidRequest<T>(RejectionCode(status));

    private static string RejectionCode(NativeMaintenanceStatus status) => status switch
    {
        NativeMaintenanceStatus.CollisionChanged => "native-maintenance-collision-changed",
        NativeMaintenanceStatus.SeparateDeletionApprovalRequired => "native-maintenance-deletion-consent-required",
        _ => "native-maintenance-review-stale"
    };

    private static Outcome<NativeMaintenanceResult> SemanticFailure(Outcome<NativeMaintenanceResult> result)
    {
        if (result is not Outcome<NativeMaintenanceResult>.Invalid { Issues: [var issue] })
            return result;
        foreach (var rejection in new[] { NativeMaintenanceStatus.Stale, NativeMaintenanceStatus.CollisionChanged,
                     NativeMaintenanceStatus.SeparateDeletionApprovalRequired })
            if (issue.Code == RejectionCode(rejection))
                return Accepted(NativeMaintenanceResult.WithoutEffects(rejection));
        return result;
    }

    private sealed record ResolvedOwner(NativeLibraryBinding Binding, NativeMaintenanceScope Scope);
}
