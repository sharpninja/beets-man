using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Configuration;

/// <summary>Previews the exact stock settings and catalog-only Item amendment in the currently selected native profile.</summary>
public sealed record PreviewNativeConfiguredItemWrite(Guid StableItemId, string Title, string? DefaultPathOverride)
    : ICommand<NativeConfiguredItemWriteReview>;

/// <summary>Approves the version and settings already shown by the owning profile.</summary>
public sealed record ApproveNativeConfiguredItemWrite(Guid ReviewId) : ICommand<bool>;

/// <summary>Discards a review before an owning write starts.</summary>
public sealed record CancelNativeConfiguredItemWrite(Guid ReviewId) : ICommand<bool>;

/// <summary>Writes an exact approved amendment, or explicitly uses the active profile defaults when no override was requested.</summary>
public sealed record CommitNativeConfiguredItemWrite(Guid StableItemId, string Title, Guid? ReviewId = null)
    : ICommand<NativeConfiguredItemWriteReceipt>;

/// <summary>Retains the visible catalog identity, reviewed native revision, and actual proposed effect.</summary>
public sealed record NativeConfiguredItemWriteReview(Guid ReviewId, NativeLibraryBinding Binding, Guid StableItemId,
    long NativeRevision, NativeConfiguredItemPlan Plan)
{
    public long ImportDefaultsRevision { get; init; }
}

/// <summary>Reports the reviewed defaults and independently verified result at the native owner.</summary>
public sealed record NativeConfiguredItemWriteReceipt(NativeConfiguredItemWriteReview Review, NativeMutationReadback? Readback,
    LibraryBatchStageReceipt? Staged = null);

/// <summary>Supplies the selected native owner and its recovery-safe owning write.</summary>
public interface INativeConfiguredItemWriteOwner
{
    Task<Outcome<NativeConfiguredItemWriteReview>> PreviewAsync(Guid review, Guid item, string title, string? path, CancellationToken token);
    Task<Outcome<NativeConfiguredItemWriteReceipt?>> ReadAttemptAsync(Guid operation, CommitNativeConfiguredItemWrite command,
        CancellationToken token);
    Task<Outcome<NativeConfiguredItemWriteReceipt>> CommitAsync(Guid operation, NativeConfiguredItemWriteReview review, CancellationToken token);
    Task<Outcome<LibraryBatchChange.NativeMetadata>> PrepareBatchAsync(Guid operation, NativeConfiguredItemWriteReview review,
        CancellationToken token);
}

/// <summary>Guards the exact visible approval before a configured write can be admitted by its owning repository.</summary>
public sealed class NativeConfiguredItemWriteHandlers(Guid origin, INativeConfiguredItemWriteOwner owner) : IDisposable,
    ICommandHandler<PreviewNativeConfiguredItemWrite, NativeConfiguredItemWriteReview>,
    ICommandHandler<ApproveNativeConfiguredItemWrite, bool>, ICommandHandler<CancelNativeConfiguredItemWrite, bool>,
    ICommandHandler<CommitNativeConfiguredItemWrite, NativeConfiguredItemWriteReceipt>
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private NativeConfiguredItemWriteReview? currentReview;
    private bool approved;
    private LibraryBatchHandlers? batches;

    /// <summary>Reuses the desktop's mutation lane so a configured write follows the same active batch as other local library edits.</summary>
    public void UseLibraryBatch(LibraryBatchHandlers handlers) => batches = handlers;

    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes
        .RegisterCommand<PreviewNativeConfiguredItemWrite, NativeConfiguredItemWriteReview>(this)
        .RegisterCommand<ApproveNativeConfiguredItemWrite, bool>(this)
        .RegisterCommand<CancelNativeConfiguredItemWrite, bool>(this)
        .RegisterCommand<CommitNativeConfiguredItemWrite, NativeConfiguredItemWriteReceipt>(this);

    public async Task<Outcome<NativeConfiguredItemWriteReview>> HandleAsync(PreviewNativeConfiguredItemWrite request, CommandContext context,
        CancellationToken token)
    {
        if (!Authorized(context, request.StableItemId, request.Title))
            return Denied<NativeConfiguredItemWriteReview>();
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var preview = await owner.PreviewAsync(Guid.NewGuid(), request.StableItemId, request.Title, request.DefaultPathOverride, token)
                .ConfigureAwait(false);
            if (preview is Outcome<NativeConfiguredItemWriteReview>.Success { Value: var reviewed })
            {
                currentReview = reviewed;
                approved = false;
            }
            return preview;
        }
        finally { gate.Release(); }
    }

    public Task<Outcome<bool>> HandleAsync(ApproveNativeConfiguredItemWrite request, CommandContext context, CancellationToken token) =>
        SetReviewDecisionAsync(request.ReviewId, true, context, token);

    public Task<Outcome<bool>> HandleAsync(CancelNativeConfiguredItemWrite request, CommandContext context, CancellationToken token) =>
        SetReviewDecisionAsync(request.ReviewId, false, context, token);

    public async Task<Outcome<NativeConfiguredItemWriteReceipt>> HandleAsync(CommitNativeConfiguredItemWrite request, CommandContext context,
        CancellationToken token)
    {
        if (!Authorized(context, request.StableItemId, request.Title) || request.ReviewId == Guid.Empty)
            return Denied<NativeConfiguredItemWriteReceipt>();
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var prior = await owner.ReadAttemptAsync(context.OperationId, request, token).ConfigureAwait(false);
            if (prior is not Outcome<NativeConfiguredItemWriteReceipt?>.Success { Value: var accepted })
                return Forward<NativeConfiguredItemWriteReceipt?, NativeConfiguredItemWriteReceipt>(prior);
            if (accepted is not null)
                return new Outcome<NativeConfiguredItemWriteReceipt>.Success(accepted);

            NativeConfiguredItemWriteReview reviewed;
            if (request.ReviewId is { } reviewId)
            {
                if (!approved || currentReview is not { } choice || choice.ReviewId != reviewId || choice.StableItemId != request.StableItemId ||
                    !string.Equals(choice.Plan.Proposed.Title, request.Title, StringComparison.Ordinal))
                    return Denied<NativeConfiguredItemWriteReceipt>();
                reviewed = choice;
            }
            else
            {
                var preview = await owner.PreviewAsync(Guid.Empty, request.StableItemId, request.Title, null, token).ConfigureAwait(false);
                if (preview is not Outcome<NativeConfiguredItemWriteReview>.Success { Value: var defaults })
                    return Forward<NativeConfiguredItemWriteReview, NativeConfiguredItemWriteReceipt>(preview);
                reviewed = defaults;
            }
            var result = await CommitThroughBatchAsync(context, reviewed, token).ConfigureAwait(false);
            if (request.ReviewId.HasValue && result is Outcome<NativeConfiguredItemWriteReceipt>.Success { Value.Readback: not null })
            {
                currentReview = null;
                approved = false;
            }
            return result;
        }
        finally { gate.Release(); }
    }

    private Task<Outcome<NativeConfiguredItemWriteReceipt>> CommitThroughBatchAsync(CommandContext context,
        NativeConfiguredItemWriteReview reviewed, CancellationToken token) => batches is { } mode
        ? mode.RouteMutationAsync<LibraryBatchChange.NativeMetadata, NativeConfiguredItemWriteReceipt>(context,
            ct => owner.CommitAsync(context.OperationId, reviewed, ct),
            ct => owner.PrepareBatchAsync(context.OperationId, reviewed, ct),
            change => change.Intent.Key.OperationId == context.OperationId && change.Intent.StableEntityId == reviewed.StableItemId &&
                change.Intent.LocalCatalogId == reviewed.Binding.LocalCatalogId && change.Intent.Configuration == reviewed.Plan.Policy &&
                string.Equals(change.Intent.Accepted?.Title, reviewed.Plan.Proposed.Title, StringComparison.Ordinal) &&
                string.Equals(change.Intent.Accepted?.RelativeAudioPath, reviewed.Plan.Proposed.RelativeAudioPath, StringComparison.Ordinal),
            (_, staged) => new(reviewed, null, staged), token)
        : owner.CommitAsync(context.OperationId, reviewed, token);

    private async Task<Outcome<bool>> SetReviewDecisionAsync(Guid id, bool confirm, CommandContext context, CancellationToken token)
    {
        if (!Authorized(context, id, "review"))
            return Denied<bool>();
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (currentReview?.ReviewId != id)
                return Denied<bool>();
            approved = confirm;
            if (!confirm)
                currentReview = null;
            return new Outcome<bool>.Success(true);
        }
        finally { gate.Release(); }
    }

    private bool Authorized(CommandContext context, Guid id, string title) =>
        id != Guid.Empty && origin != Guid.Empty && context.Request.OriginInstanceId == origin &&
        context.Request.DirectCatalog is null && context.OperationId != Guid.Empty && context.Request.CorrelationId != Guid.Empty &&
        !string.IsNullOrWhiteSpace(title);

    private static Outcome<T> Denied<T>() => new Outcome<T>.Invalid([new("native-configured-item-approval-required")]);

    private static Outcome<TOut> Forward<TIn, TOut>(Outcome<TIn> result) => result switch
    {
        Outcome<TIn>.Invalid invalid => new Outcome<TOut>.Invalid(invalid.Issues),
        Outcome<TIn>.Conflict conflict => new Outcome<TOut>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TIn>.DependencyFailure failure => new Outcome<TOut>.DependencyFailure(failure.Code, failure.Retryable),
        Outcome<TIn>.Cancelled => new Outcome<TOut>.Cancelled(),
        _ => throw new InvalidOperationException("Expected a failed native configured write result.")
    };

    public void Dispose() => gate.Dispose();
}
