using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Stores the exact local plan and publishes approved shared catalog membership changes.</summary>
/// <remarks>2026-11-30: Keep reviewed catalog effects scoped for FR-PEERSYNC-001#ac-committed-records.</remarks>
public interface IDirectPeerRemoval
{
    /// <summary>Creates a local plan against the reviewed catalog revision.</summary>
    Task<Outcome<RemovalPlan>> PreviewAsync(GetRemovalPlan query, CancellationToken token);

    /// <summary>Reads the stored plan by its exact identity across restarts.</summary>
    Task<Outcome<RemovalPlan>> ReadAsync(Guid plan, CancellationToken token);

    /// <summary>Prepares the approved catalog-only plan for the existing private batch.</summary>
    Task<Outcome<LibraryBatchChange.Remove>> PrepareAsync(RemovalPlan plan, RemovalApproval approval, CancellationToken token);

    /// <summary>Commits the approved tombstones and published job receipt.</summary>
    Task<Outcome<LibraryJobReceipt>> PublishAsync(RemovalPlan plan, Guid operation, CancellationToken token);
}

/// <summary>Uses the normal removal commands for a selected direct peer catalog.</summary>
/// <remarks>2026-11-30: Reuse local review and revert for FR-LIBRARY-002#ac-batch-local and FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed class DirectPeerRemovalHandlers(IDirectPeerRemoval removal, LibraryBatchHandlers batches) :
    IQueryHandler<GetRemovalPlan, RemovalPlan>, ICommandHandler<RemoveTracks, LibraryJobReceipt>
{
    /// <summary>Registers the normal preview and explicit catalog confirmation.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes.RegisterQuery<GetRemovalPlan, RemovalPlan>(this)
        .RegisterCommand<RemoveTracks, LibraryJobReceipt>(this);

    /// <inheritdoc />
    public Task<Outcome<RemovalPlan>> HandleAsync(GetRemovalPlan query, RequestContext context, CancellationToken token) =>
        query.Mode == RemovalMode.CatalogOnly ? removal.PreviewAsync(query, token) : Task.FromResult<Outcome<RemovalPlan>>(UnavailableMode<RemovalPlan>());

    /// <inheritdoc />
    public async Task<Outcome<LibraryJobReceipt>> HandleAsync(RemoveTracks command, CommandContext context, CancellationToken token)
    {
        if (command.PlanId == Guid.Empty || command.ExpectedCatalogRevision <= 0 || command.Approval is not { } approval || approval.PlanId != command.PlanId)
            return new Outcome<LibraryJobReceipt>.Invalid([new("invalid-library-maintenance-approval")]);
        if (approval.Mode != RemovalMode.CatalogOnly)
            return UnavailableMode<LibraryJobReceipt>();
        var read = await removal.ReadAsync(command.PlanId, token).ConfigureAwait(false);
        if (read is not Outcome<RemovalPlan>.Success { Value: var plan })
            return LibraryBatchHandlers.CopyFailure<RemovalPlan, LibraryJobReceipt>(read);
        if (command.ExpectedCatalogRevision != plan.CatalogRevision || command.ReviewedPlan is { } reviewed && !Matches(reviewed, plan))
            return new Outcome<LibraryJobReceipt>.Invalid([new("library-maintenance-preview-mismatch")]);

        return await batches.RouteMutationAsync<LibraryBatchChange.Remove, LibraryJobReceipt>(context,
            ct => removal.PublishAsync(plan, context.OperationId, ct), ct => removal.PrepareAsync(plan, approval, ct),
            prior => prior.Approval == approval && Matches(prior.Plan with { LibraryId = plan.LibraryId }, plan),
            (_, receipt) => new(Guid.Empty, plan.LibraryId, receipt.Version.Revision, receipt), token).ConfigureAwait(false);
    }

    /// <summary>Compares the exact plan fields and ordered target identities.</summary>
    /// <remarks>2026-11-30: Fence supplied or persisted removal intent for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    public static bool Matches(RemovalPlan left, RemovalPlan right) => left.PlanId == right.PlanId && left.LibraryId == right.LibraryId &&
        left.CatalogRevision == right.CatalogRevision && IsCatalogOnly(left) && IsCatalogOnly(right) && left.TrackIds.SequenceEqual(right.TrackIds);

    /// <summary>Checks that a plan contains only catalog targets and grants no audio or share effects.</summary>
    /// <remarks>2026-11-30: Keep removal authority local to the shared catalog for FR-PEERSYNC-001#ac-committed-records.</remarks>
    public static bool IsCatalogOnly(RemovalPlan plan) => plan.Mode == RemovalMode.CatalogOnly && plan.ShareMembership is null &&
        !plan.AudioPaths.IsDefault && plan.AudioPaths.IsEmpty && !plan.TrackIds.IsDefaultOrEmpty;

    private static Outcome<T>.Invalid UnavailableMode<T>() => new([new("direct-peer-audio-removal-unavailable")]);
}
