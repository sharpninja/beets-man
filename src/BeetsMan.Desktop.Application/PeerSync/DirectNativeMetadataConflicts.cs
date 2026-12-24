using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Reads the held native metadata conflicts for one exact admitted Direct replica.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps competing local and peer values reviewable after restart.</remarks>
public sealed record GetDirectNativeMetadataConflicts(DirectPeerCatalogTarget Target) : IQuery<ImmutableArray<DirectNativeMetadataConflict>>;

/// <summary>Binds a reviewed choice to the owning conflict, author position, agreement and both exact retained variants.</summary>
public sealed record DirectNativeMetadataConflictToken(Guid ConflictId, DirectNativeEditScope Scope, Guid LocalCatalogId,
    Guid IncomingOperationId, long IncomingPosition, string AuthoredFrameDigest, string AuthorApprovalDigest, string RecipientApprovalDigest, string HeldObservationDigest);

/// <summary>Presents the retained disagreement and its independent local and peer values without applying either version.</summary>
public sealed record DirectNativeMetadataConflict(DirectNativeMetadataConflictToken Token, Guid StableEntityId, NativeEntityKind Kind,
    long ThroughPosition, long? ExpectedNativeRevision, long? ObservedNativeRevision, NativeEntityRecord? Base, NativeEntityRecord? Local,
    NativeEntityRecord? Peer, bool HasActiveConsent, DirectNativeLocalResolutionResult? AuthorCompetition = null,
    DirectNativeConflictReviewState ReviewState = DirectNativeConflictReviewState.Available);

/// <summary>Describes whether this held conflict is available, awaiting verification, or retaining newer author evidence.</summary>
public enum DirectNativeConflictReviewState { Available, AwaitingAuthor, AuthorCompeting, KeepPeerPrepared }

/// <summary>Identifies the variant the listener is considering.</summary>
public enum DirectNativeMetadataChoice { KeepLocal = 1, KeepPeer = 2 }

/// <summary>Checks whether the exact held conflict and current consent still support the reviewed choice.</summary>
/// <remarks>2026-12-05: This query selects the intended value for review. Owning application and peer convergence require a separately verified operation.</remarks>
public sealed record ReviewDirectNativeMetadataResolution(DirectPeerCatalogTarget Target, DirectNativeMetadataConflictToken Expected,
    DirectNativeMetadataChoice Choice) : IQuery<DirectNativeMetadataResolutionReview>;

/// <summary>Returns a scoped choice and value for review without changing native state or either cursor.</summary>
public sealed record DirectNativeMetadataResolutionReview(DirectNativeMetadataConflictToken Token, DirectNativeMetadataChoice Choice,
    Guid StableEntityId, NativeEntityKind Kind, NativeEntityRecord? SelectedValue);

/// <summary>Reads native conflict evidence from the original owning receipt, journal and exact current authority.</summary>
public interface IDirectNativeMetadataConflictReader
{
    /// <summary>Returns detached variants for the selected local replica.</summary>
    Task<Outcome<ImmutableArray<DirectNativeMetadataConflict>>> ReadAsync(DirectPeerCatalogTarget target, Guid localInstanceId,
        bool requireActiveConsent, CancellationToken token);
}

/// <summary>Exposes native conflict inspection and exact guarded review as distinct read-only requests.</summary>
public sealed class DirectNativeMetadataConflictHandlers(IDirectNativeMetadataConflictReader reader) :
    IQueryHandler<GetDirectNativeMetadataConflicts, ImmutableArray<DirectNativeMetadataConflict>>,
    IQueryHandler<ReviewDirectNativeMetadataResolution, DirectNativeMetadataResolutionReview>
{
    /// <summary>Registers the separate native conflict review routes.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes
        .RegisterQuery<GetDirectNativeMetadataConflicts, ImmutableArray<DirectNativeMetadataConflict>>(this)
        .RegisterQuery<ReviewDirectNativeMetadataResolution, DirectNativeMetadataResolutionReview>(this);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<DirectNativeMetadataConflict>>> HandleAsync(GetDirectNativeMetadataConflicts request,
        RequestContext context, CancellationToken token) => ValidTarget(request.Target, context)
        ? reader.ReadAsync(request.Target, context.OriginInstanceId!.Value, requireActiveConsent: false, token)
        : Task.FromResult(Invalid<ImmutableArray<DirectNativeMetadataConflict>>());

    /// <inheritdoc />
    public async Task<Outcome<DirectNativeMetadataResolutionReview>> HandleAsync(ReviewDirectNativeMetadataResolution request,
        RequestContext context, CancellationToken token)
    {
        if (!ValidTarget(request.Target, context) || request.Expected is not { ConflictId: var conflictId, Scope: { } scope } ||
            conflictId == Guid.Empty || scope.AgreementId != request.Target.AgreementId || request.Expected.LocalCatalogId != request.Target.LocalCatalogId ||
            request.Choice is not (DirectNativeMetadataChoice.KeepLocal or DirectNativeMetadataChoice.KeepPeer))
            return Invalid<DirectNativeMetadataResolutionReview>();
        var current = await reader.ReadAsync(request.Target, context.OriginInstanceId!.Value, requireActiveConsent: true, token).ConfigureAwait(false);
        if (current is not Outcome<ImmutableArray<DirectNativeMetadataConflict>>.Success { Value: var conflicts })
            return LibraryBatchHandlers.CopyFailure<ImmutableArray<DirectNativeMetadataConflict>, DirectNativeMetadataResolutionReview>(current);
        var held = conflicts.SingleOrDefault(conflict => conflict.Token.ConflictId == conflictId);
        if (held is null || held.Token != request.Expected)
            return new Outcome<DirectNativeMetadataResolutionReview>.Conflict("direct-native-conflict-review-stale", null);
        var value = request.Choice == DirectNativeMetadataChoice.KeepLocal ? held.Local : held.Peer;
        return new Outcome<DirectNativeMetadataResolutionReview>.Success(new(held.Token, request.Choice, held.StableEntityId, held.Kind, value));
    }

    private static bool ValidTarget(DirectPeerCatalogTarget target, RequestContext context) =>
        target.AgreementId != Guid.Empty && target.LocalCatalogId != Guid.Empty && context.OriginInstanceId is { } origin && origin != Guid.Empty &&
        (context.DirectCatalog is null || context.DirectCatalog == target);

    private static Outcome<T> Invalid<T>() => new Outcome<T>.Invalid([new("direct-native-conflict-scope-invalid")]);
}
