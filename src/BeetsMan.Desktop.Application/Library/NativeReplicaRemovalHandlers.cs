using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Owns maintenance for the explicitly selected writable native replica.</summary>
public interface INativeReplicaRemoval
{
    /// <summary>Reads the exact selected catalog and stores an immutable preview without applying it.</summary>
    Task<Outcome<NativeRemovalPreview>> PreviewAsync(GetRemovalPlan query, CancellationToken token);

    /// <summary>Loads a preview from its original local owner.</summary>
    Task<Outcome<NativeRemovalPreview>> ReadAsync(Guid planId, CancellationToken token);

    /// <summary>Confirms that the reviewed Items still match the native and private catalog state.</summary>
    Task<Outcome<bool>> CheckAsync(NativeRemovalPreview preview, CancellationToken token);

    /// <summary>Publishes the approved scoped native catalog and optional local audio effects.</summary>
    Task<Outcome<LibraryJobReceipt>> PublishAsync(NativeRemovalPreview preview, Guid operationId, CancellationToken token);

    /// <summary>Returns the owning job state, including unresolved physical effects.</summary>
    Task<Outcome<LibraryJobStatus>> ReadJobAsync(Guid jobId, CancellationToken token);
}

/// <summary>Routes each explicit removal approval through the existing local batch or native mutation path.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review separates the exact file approval from metadata delivery.</remarks>
public sealed class NativeReplicaRemovalHandlers(LibraryBatchScope scope, Guid jobLibraryId, INativeReplicaRemoval owner, LibraryBatchHandlers batches)
    : IQueryHandler<GetRemovalPlan, RemovalPlan>, ICommandHandler<RemoveTracks, LibraryJobReceipt>
{
    /// <summary>Registers the existing maintenance requests for the selected native catalog.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes
        .RegisterQuery<GetRemovalPlan, RemovalPlan>(this)
        .RegisterCommand<RemoveTracks, LibraryJobReceipt>(this);

    /// <inheritdoc />
    public async Task<Outcome<RemovalPlan>> HandleAsync(GetRemovalPlan query, RequestContext context, CancellationToken token)
    {
        if (!Authorized(context) || query.LibraryId != jobLibraryId || query.CatalogRevision <= 0 || !Enum.IsDefined(query.Mode) ||
            query.TrackIds.IsDefaultOrEmpty || query.TrackIds.Contains(Guid.Empty) || query.TrackIds.Distinct().Count() != query.TrackIds.Length)
            return Invalid<RemovalPlan>("invalid-library-maintenance-selection");
        var result = await owner.PreviewAsync(query, token).ConfigureAwait(false);
        if (result is not Outcome<NativeRemovalPreview>.Success { Value: var preview })
            return LibraryBatchHandlers.CopyFailure<NativeRemovalPreview, RemovalPlan>(result);
        return InScope(preview) && preview.Plan.CatalogRevision == query.CatalogRevision && preview.Plan.Mode == query.Mode &&
            preview.Plan.TrackIds.SequenceEqual(query.TrackIds)
            ? new Outcome<RemovalPlan>.Success(preview.Plan) : Invalid<RemovalPlan>("library-maintenance-preview-mismatch");
    }

    /// <inheritdoc />
    public async Task<Outcome<LibraryJobReceipt>> HandleAsync(RemoveTracks command, CommandContext context, CancellationToken token)
    {
        if (!Authorized(context.Request) || context.OperationId == Guid.Empty || command.PlanId == Guid.Empty ||
            command.ExpectedCatalogRevision <= 0 || command.Approval is not { } approval ||
            approval.PlanId != command.PlanId || !Enum.IsDefined(approval.Mode))
            return Invalid<LibraryJobReceipt>("invalid-library-maintenance-approval");
        var read = await owner.ReadAsync(command.PlanId, token).ConfigureAwait(false);
        if (read is not Outcome<NativeRemovalPreview>.Success { Value: var preview })
            return LibraryBatchHandlers.CopyFailure<NativeRemovalPreview, LibraryJobReceipt>(read);
        if (!InScope(preview) || preview.Plan.PlanId != command.PlanId || preview.Plan.Mode != approval.Mode ||
            preview.Plan.CatalogRevision != command.ExpectedCatalogRevision ||
            command.ReviewedPlan is { } reviewed && !preview.MatchesPlan(reviewed))
            return Invalid<LibraryJobReceipt>("library-maintenance-preview-mismatch");

        return await batches.RouteMutationAsync<LibraryBatchChange.Remove, LibraryJobReceipt>(context,
            ct => owner.PublishAsync(preview, context.OperationId, ct), StageAsync,
            prior => prior.Approval == approval && prior.Native is { } native && native.Matches(preview, context.OperationId),
            (_, receipt) => new(Guid.Empty, jobLibraryId, receipt.Version.Revision, receipt), token).ConfigureAwait(false);

        async Task<Outcome<LibraryBatchChange.Remove>> StageAsync(CancellationToken ct)
        {
            var check = await owner.CheckAsync(preview, ct).ConfigureAwait(false);
            return check switch
            {
                Outcome<bool>.Success { Value: true } => new Outcome<LibraryBatchChange.Remove>.Success(
                    new(preview.Plan with { LibraryId = scope.LibraryId }, approval, preview)),
                Outcome<bool>.Success => Invalid<LibraryBatchChange.Remove>("native-removal-preview-stale"),
                _ => LibraryBatchHandlers.CopyFailure<bool, LibraryBatchChange.Remove>(check)
            };
        }
    }

    /// <summary>Reads a removal job through its originating selected catalog.</summary>
    public Task<Outcome<LibraryJobStatus>> ReadJobAsync(GetLibraryJob query, RequestContext context, CancellationToken token) =>
        Authorized(context) && query.JobId != Guid.Empty ? owner.ReadJobAsync(query.JobId, token) :
            Task.FromResult(Invalid<LibraryJobStatus>("native-removal-job-scope-invalid"));

    private bool Authorized(RequestContext request) => request.OriginInstanceId == scope.OriginInstanceId &&
        request.DirectCatalog == scope.NativeDirectCatalog && request.CorrelationId != Guid.Empty;

    private bool InScope(NativeRemovalPreview preview) => preview.Scope == scope && preview.Plan.LibraryId == jobLibraryId && preview.IsExact();

    private static Outcome<T> Invalid<T>(string code) => new Outcome<T>.Invalid([new(code)]);
}
